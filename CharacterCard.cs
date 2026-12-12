using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Godot;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Saves;

namespace CharaLib;

internal sealed record CardMetadata(int Format, string Game, string CharacterType, string? AfterModels,
    bool SynchronousRunPreload, string? SettingsEntry, string? Description);

internal sealed partial record CharacterCard(
    CardMetadata Metadata, ModManifest Manifest, byte[] ManifestData, byte[] Dll, byte[]? Pck, byte[] Png,
    string Digest, string Filename)
{
    private const int MaxSize = 80 * 1024 * 1024;
    private const int MaxCoverDimension = 4096;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal string Id => Manifest.id!;
    internal string DisplayName => string.IsNullOrWhiteSpace(Preview?.Title) ? Manifest.name ?? Id : Preview.Title;
    internal CharacterPreview? Preview { get; init; }
    internal ModelId DeclaredCharacterId => new(ModelId.SlugifyCategory(nameof(CharacterModel)),
        StringHelper.Slugify(Metadata.CharacterType.Split(['.', '+'])[^1]));

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_.-]{0,79}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ModIdPattern();

    [GeneratedRegex(@"\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|\z)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex WindowsDeviceName();

    public static CharacterCard Read(string path, bool verifyCover = false)
    {
        try
        {
            using var file = File.OpenRead(path);
            var png = new byte[CheckedPngSize(file)];
            file.ReadExactly(png);
            if (file.ReadByte() != -1)
                throw new InvalidDataException("读取时 PNG 文件发生变化。请重新选择文件。");
            return ReadPackage(png, Path.GetFileName(path), verifyCover);
        }
        catch (EndOfStreamException error)
        {
            throw new InvalidDataException("PNG 角色卡不完整。请重新获取作者发送的原始文件。", error);
        }
    }

    private static CharacterCard ReadPackage(byte[] png, string filename, bool verifyCover)
    {
        using var source = new MemoryStream(png, writable: false);
        var (offset, length) = ReadPng(source, checkPayloadChecksum: true);
        CheckZipDirectory(png.AsSpan(offset, length));
        using var zip = new ZipArchive(new MemoryStream(png, offset, length, writable: false), ZipArchiveMode.Read);
        if (zip.Entries.Count is < 3 or > 5 ||
            zip.Entries.Select(e => e.FullName).Distinct(StringComparer.Ordinal).Count() != zip.Entries.Count ||
            zip.Entries.Any(e => e.FullName is not ("card.json" or "mod.json" or "mod.dll" or "assets.pck" or "preview.json")) ||
            zip.Entries.Any(e => e.Length is <= 0 or > MaxSize) ||
            zip.Entries.Sum(e => e.Length) > MaxSize)
            throw new InvalidDataException("角色卡的文件清单无效。");

        var metadataBytes = ReadEntry(zip, "card.json", 16384);
        var manifestData = ReadEntry(zip, "mod.json", 65536);
        CardMetadata? metadata;
        ModManifest? manifest;
        try
        {
            metadata = JsonSerializer.Deserialize<CardMetadata>(metadataBytes, Json);
            using var manifestStream = new MemoryStream(manifestData, writable: false);
            // Use the game's manifest schema without running its legacy migration or logging on the reader thread.
            manifest = JsonSerializer.Deserialize(manifestStream, JsonSerializationUtility.GetTypeInfo<ModManifest>());
        }
        catch (JsonException error) when (error.Path?.StartsWith("$.dependencies", StringComparison.Ordinal) == true)
        {
            throw new InvalidDataException("角色卡的依赖清单无效。请联系作者更新并重新打包。", error);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidDataException("角色卡的配置文件不是有效的 JSON 数据。", error);
        }
        if (metadata is not { Format: 1 } || string.IsNullOrWhiteSpace(metadata.CharacterType))
            throw new InvalidDataException(CharaStyle.Local("角色卡格式无效。请使用第 1 版角色卡。",
                "The character card format is invalid. Use a version-1 character card."));
        var game = GameCompatibility.CurrentVersion;
        if (metadata.Game != game || !GameCompatibility.Supports(game))
            throw new InvalidDataException(CharaStyle.Local(
                $"这张卡面向 STS2 {metadata.Game}。当前游戏版本为 {game}。",
                $"This card targets STS2 {metadata.Game}. The current game version is {game}."));
        if (manifest is not { hasDll: true, id: { } id } || !ModIdPattern().IsMatch(id) ||
            id.EndsWith('.') || WindowsDeviceName().IsMatch(id) ||
            manifest.hasPck != (zip.GetEntry("assets.pck") != null))
            throw new InvalidDataException("模组清单与角色卡的内容不符。");
        if (!TryVersion(manifest.version, out _))
            throw new InvalidDataException("角色模组的版本号无效。请联系作者更新。");
        if (manifest.minGameVersion is { } minimum)
        {
            if (!TryVersion(minimum, out var minimumVersion))
                throw new InvalidDataException("角色模组声明的最低游戏版本无效。");
            if (minimumVersion.CompareTo(SemanticVersion.FromString(metadata.Game)) > 0)
                throw new InvalidDataException($"此角色模组需要 STS2 {minimum} 或更高版本。");
        }
        if (manifest.dependencies?.Any(dependency => dependency == null || string.IsNullOrWhiteSpace(dependency.id) ||
            (dependency.minVersion != null && !TryVersion(dependency.minVersion, out _))) == true)
            throw new InvalidDataException("角色模组的依赖清单无效。请联系作者更新。");

        var cover = verifyCover || GameCompatibility.Workshop ? ExtractCover(source, png.Length, offset, length) : null;
#if CHARALIB_WORKSHOP
        byte[] dll = [];
        byte[]? pck = null;
#else
        var dll = ReadEntry(zip, "mod.dll", MaxSize);
        CheckManagedAssembly(dll, metadata);
        var pck = manifest.hasPck ? ReadEntry(zip, "assets.pck", MaxSize) : null;
        if (pck != null && !pck.AsSpan().StartsWith("GDPC"u8))
            throw new InvalidDataException("角色资源包不是有效的 Godot PCK 文件。");
#endif
        if (verifyCover)
        {
            using var image = new Image();
            if (image.LoadPngFromBuffer(cover!) != Error.Ok || image.IsEmpty())
                throw new InvalidDataException(CharaStyle.Local("无法解码角色卡封面。请联系作者重新导出 PNG。",
                    "The character card cover cannot be decoded. Ask the author to export the PNG again."));
        }
        var preview = zip.GetEntry("preview.json") is { Length: <= CharacterPreviewJson.SizeLimit }
            ? CharacterPreviewJson.Read(ReadEntry(zip, "preview.json", CharacterPreviewJson.SizeLimit))
            : null;
        return new CharacterCard(metadata, manifest, manifestData, dll, pck, GameCompatibility.Workshop ? cover! : png,
            Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant(), filename) { Preview = preview };
    }

    // The cover and album description can change without changing the character.
    internal string GetContentDigest()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(JsonSerializer.SerializeToUtf8Bytes(Metadata with { Description = null }, Json));
        Append(ManifestData);
        Append(Dll);
        Append(Pck ?? []);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();

        void Append(ReadOnlySpan<byte> data)
        {
            Span<byte> length = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(length, data.Length);
            hash.AppendData(length);
            hash.AppendData(data);
        }
    }

    internal static byte[] ReadCover(string path)
    {
        using var file = File.OpenRead(path);
        var size = CheckedPngSize(file);
        if (GameCompatibility.Workshop)
        {
            var cover = new byte[size];
            file.ReadExactly(cover);
            return cover;
        }
        var (offset, length) = ReadPng(file, checkPayloadChecksum: false);
        return ExtractCover(file, size, offset, length);
    }

    private static byte[] ExtractCover(Stream png, int size, int offset, int length)
    {
        var cover = new byte[size - length - 12];
        png.Position = 0;
        png.ReadExactly(cover.AsSpan(0, offset - 8));
        png.Position = offset + length + 4;
        png.ReadExactly(cover.AsSpan(offset - 8));
        return cover;
    }

    private static int CheckedPngSize(Stream file) => file.Length is >= 33 and <= MaxSize
        ? (int)file.Length
        : throw new InvalidDataException("角色卡的文件大小无效，最多支持 80 MiB。");

    private static (int Offset, int Length) ReadPng(Stream png, bool checkPayloadChecksum)
    {
        Span<byte> header = stackalloc byte[8];
        png.ReadExactly(header);
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!header.SequenceEqual(signature))
            throw new InvalidDataException("请选择原始 PNG 角色卡。");

        var crc = new Crc32();
        Span<byte> buffer = stackalloc byte[8192];
        (int Offset, int Length)? payload = null;
        var hasHeader = false;
        var hasPalette = false;
        var hasImageData = false;
        var imageSequenceEnded = false;
        var imageBytes = 0;
        byte color = 0;
        byte depth = 0;
        while (png.Position <= png.Length - 12)
        {
            png.ReadExactly(header);
            var length = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (length > png.Length - png.Position - 4)
                throw new InvalidDataException("PNG 数据块不完整。");
            var count = (int)length;
            ReadOnlySpan<byte> type = header[4..];
            var isHeader = type.SequenceEqual("IHDR"u8);
            var isPalette = type.SequenceEqual("PLTE"u8);
            var isImage = type.SequenceEqual("IDAT"u8);
            var isPayload = type.SequenceEqual("scRd"u8);
            var isEnd = type.SequenceEqual("IEND"u8);
            if (!hasHeader && !isHeader)
                throw new InvalidDataException("PNG 缺少有效的图像头。");
            if (isHeader && (hasHeader || count != 13))
                throw new InvalidDataException("PNG 图像头无效。");
            if (isPalette && (hasPalette || hasImageData || color is 0 or 4 ||
                count is < 3 or > 768 || count % 3 != 0 || (color == 3 && count / 3 > (1 << depth))))
                throw new InvalidDataException("PNG 调色板无效。");
            if (isImage && (imageSequenceEnded || (color == 3 && !hasPalette)))
                throw new InvalidDataException("PNG 图像数据块顺序无效。");
            if (!isHeader && !isPalette && !isImage && !isEnd && (type[0] & 0x20) == 0)
                throw new InvalidDataException("PNG 含有不支持的图像数据块。");
            imageSequenceEnded |= hasImageData && !isImage;
            hasPalette |= isPalette;
            if (isImage)
            {
                hasImageData = true;
                imageBytes += count;
            }
            if (isPayload)
            {
                if (payload != null || count == 0)
                    throw new InvalidDataException("PNG 角色卡数据块无效。");
                payload = ((int)png.Position, count);
                if (!checkPayloadChecksum)
                {
                    png.Position += count + 4;
                    continue;
                }
            }
            crc.Reset();
            crc.Append(type);
            for (var remaining = count; remaining > 0;)
            {
                var part = buffer[..Math.Min(remaining, buffer.Length)];
                png.ReadExactly(part);
                crc.Append(part);
                remaining -= part.Length;
            }
            if (isHeader)
            {
                CheckImageHeader(buffer[..13], out color, out depth);
                hasHeader = true;
            }
            png.ReadExactly(header[..4]);
            if (crc.GetCurrentHashAsUInt32() != BinaryPrimitives.ReadUInt32BigEndian(header))
                throw new InvalidDataException("PNG 数据校验失败。请重新获取作者发送的原始文件。");
            if (isEnd)
            {
                if (count != 0 || imageBytes == 0 || png.Position != png.Length)
                    throw new InvalidDataException("PNG 结束块无效。");
                return payload ?? throw new InvalidDataException("图片缺少角色包。请使用作者发送的原文件。");
            }
        }
        throw new InvalidDataException("PNG 数据不完整。");
    }

    private static void CheckImageHeader(ReadOnlySpan<byte> header, out byte color, out byte depth)
    {
        var width = BinaryPrimitives.ReadUInt32BigEndian(header);
        var height = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
        if (width is 0 or > MaxCoverDimension || height is 0 or > MaxCoverDimension)
            throw new InvalidDataException($"角色卡封面的最长边最多为 {MaxCoverDimension} 像素。");
        depth = header[8];
        color = header[9];
        var supportedDepth = color switch
        {
            0 => depth is 1 or 2 or 4 or 8 or 16,
            3 => depth is 1 or 2 or 4 or 8,
            2 or 4 or 6 => depth is 8 or 16,
            _ => false
        };
        if (!supportedDepth || header[10] != 0 || header[11] != 0 || header[12] > 1)
            throw new InvalidDataException("PNG 图像格式无效。请将封面重新保存为标准 PNG。");
    }

    private static void CheckZipDirectory(ReadOnlySpan<byte> zip)
    {
        // Each supported package has a short, single-disk directory. Bound the directory before ZipArchive allocates entries.
        const int endSize = 22;
        const int entrySize = 46;
        for (var end = zip.Length - endSize; end >= Math.Max(0, zip.Length - endSize - ushort.MaxValue); end--)
        {
            if (!zip.Slice(end, 4).SequenceEqual("PK\x05\x06"u8) ||
                BinaryPrimitives.ReadUInt16LittleEndian(zip[(end + 20)..]) != zip.Length - end - endSize)
                continue;

            var records = BinaryPrimitives.ReadUInt16LittleEndian(zip[(end + 10)..]);
            var directoryLength = BinaryPrimitives.ReadUInt32LittleEndian(zip[(end + 12)..]);
            var directoryStart = BinaryPrimitives.ReadUInt32LittleEndian(zip[(end + 16)..]);
            if (records is < 3 or > 5 || BinaryPrimitives.ReadUInt32LittleEndian(zip[(end + 4)..]) != 0 ||
                BinaryPrimitives.ReadUInt16LittleEndian(zip[(end + 8)..]) != records ||
                (ulong)directoryStart + directoryLength != (ulong)end)
                break;

            var position = (int)directoryStart;
            for (var record = 0; record < records; record++)
            {
                if (position > end - entrySize || !zip.Slice(position, 4).SequenceEqual("PK\x01\x02"u8))
                    break;
                var nameSize = BinaryPrimitives.ReadUInt16LittleEndian(zip[(position + 28)..]);
                var extraSize = BinaryPrimitives.ReadUInt16LittleEndian(zip[(position + 30)..]);
                var commentSize = BinaryPrimitives.ReadUInt16LittleEndian(zip[(position + 32)..]);
                position += entrySize + nameSize + extraSize + commentSize;
                if (record == records - 1 && position == end)
                    return;
            }
            break;
        }
        throw new InvalidDataException("角色卡的压缩包文件清单损坏或使用了不支持的格式。");
    }

    private static void CheckManagedAssembly(byte[] dll, CardMetadata card)
    {
        const string message = "角色卡内的 DLL 不是有效的 .NET 模组程序集。";
        try
        {
            using var reader = new PEReader(new MemoryStream(dll, writable: false));
            if (!reader.HasMetadata)
                throw new InvalidDataException(message);
            var metadata = reader.GetMetadataReader();
            if (!metadata.IsAssembly)
                throw new InvalidDataException(message);

            var character = FindType(metadata, card.CharacterType);
            if (character.IsNil)
                throw new InvalidDataException("角色卡指定的角色类不在包内 DLL 中。请联系作者重新打包。");
            var type = metadata.GetTypeDefinition(character);
            if ((type.Attributes & TypeAttributes.Abstract) != 0 || type.GetGenericParameters().Count != 0)
                throw new InvalidDataException("角色卡必须指向可实例化的角色类。请联系作者重新打包。");
            if (!string.IsNullOrWhiteSpace(card.AfterModels))
                CheckInitializationMethod(metadata, card.AfterModels);
        }
        catch (BadImageFormatException error)
        {
            throw new InvalidDataException(message, error);
        }
    }

    private static TypeDefinitionHandle FindType(MetadataReader metadata, string name)
    {
        var leaf = name[(Math.Max(name.LastIndexOf('.'), name.LastIndexOf('+')) + 1)..];
        foreach (var handle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(handle);
            if (metadata.StringComparer.Equals(type.Name, leaf) && GetTypeName(metadata, handle) == name)
                return handle;
        }
        return default;
    }

    private static void CheckInitializationMethod(MetadataReader metadata, string entry)
    {
        var separator = entry.LastIndexOf('.');
        if (separator > 0 && separator < entry.Length - 1)
        {
            var owner = FindType(metadata, entry[..separator]);
            if (!owner.IsNil)
            {
                var type = metadata.GetTypeDefinition(owner);
                var name = entry[(separator + 1)..];
                if (type.GetGenericParameters().Count == 0 && type.GetMethods().Any(handle =>
                    IsInitializationMethod(metadata, metadata.GetMethodDefinition(handle), name))) return;
            }
        }
        throw new InvalidDataException(CharaStyle.Local(
            $"--after-models 入口 {entry} 无效。请指定包内 DLL 中无参数、非泛型的静态 void 方法，然后重新打包。",
            $"Invalid --after-models entry {entry}. Repack the card with a non-generic static void method with no arguments in the bundled DLL."));
    }

    private static bool IsInitializationMethod(MetadataReader metadata, MethodDefinition method, string name)
    {
        if ((method.Attributes & (MethodAttributes.Static | MethodAttributes.Abstract)) != MethodAttributes.Static ||
            !metadata.StringComparer.Equals(method.Name, name)) return false;
        var signature = metadata.GetBlobReader(method.Signature);
        var header = signature.ReadSignatureHeader();
        if (header.Kind != SignatureKind.Method || header.IsGeneric || header.IsInstance ||
            header.CallingConvention != SignatureCallingConvention.Default || signature.ReadCompressedInteger() != 0)
            return false;
        var result = signature.ReadSignatureTypeCode();
        while (result is SignatureTypeCode.RequiredModifier or SignatureTypeCode.OptionalModifier)
        {
            signature.ReadTypeHandle();
            result = signature.ReadSignatureTypeCode();
        }
        return result == SignatureTypeCode.Void;
    }

    private static string GetTypeName(MetadataReader metadata, TypeDefinitionHandle handle)
    {
        var names = new Stack<string>();
        var visited = new HashSet<TypeDefinitionHandle>();
        while (visited.Add(handle))
        {
            var type = metadata.GetTypeDefinition(handle);
            names.Push(metadata.GetString(type.Name));
            handle = type.GetDeclaringType();
            if (handle.IsNil)
            {
                var rootNamespace = metadata.GetString(type.Namespace);
                var name = string.Join("+", names);
                return rootNamespace.Length == 0 ? name : rootNamespace + "." + name;
            }
        }
        throw new BadImageFormatException("The type's declaring chain contains a cycle.");
    }

    private static bool TryVersion(string? text, out SemanticVersion version)
    {
        version = null!;
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            if (!SemanticVersion.TryFromString(text, out var parsed) || parsed == null)
                return false;
            version = parsed;
            return true;
        }
        catch (OverflowException) { return false; }
    }

    private static byte[] ReadEntry(ZipArchive zip, string name, int limit)
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"角色卡缺少 {name}。");
        if (entry.Length is <= 0 || entry.Length > limit)
            throw new InvalidDataException($"角色卡文件 {name} 的大小无效。");
        var buffer = new byte[(int)entry.Length];
        bool hasTrailingData;
        try
        {
            using var source = entry.Open();
            source.ReadExactly(buffer);
            hasTrailingData = source.ReadByte() != -1;
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            throw new InvalidDataException($"无法解压角色卡内的 {name}。请重新获取原始文件。", error);
        }
        if (hasTrailingData || Crc32.HashToUInt32(buffer) != entry.Crc32)
            throw new InvalidDataException($"角色卡文件 {name} 校验失败。请重新获取原始文件。");
        return buffer;
    }
}

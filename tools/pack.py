"""Package a compatible STS2 mod as a PNG with a private scRd chunk."""

import argparse
import io
import json
import os
import re
import struct
import tempfile
import zipfile
import zlib
from pathlib import Path

PNG = b"\x89PNG\r\n\x1a\n"
LIMIT = 80 * 1024 * 1024
MAX_COVER_DIMENSION = 4096
MANIFEST_LIMIT = 65536
METADATA_LIMIT = 16384
DEFAULT_GAME = "0.115.0"
SUPPORTED_GAMES = ("0.111.1", "0.114.0", DEFAULT_GAME)
MOD_ID = re.compile(r"[A-Za-z][A-Za-z0-9_.-]{0,79}")
VERSION = re.compile(r"v?([0-9]+)\.([0-9]+)\.([0-9]+)(-[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*)?"
                     r"(?:\+[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*)?")
WINDOWS_DEVICE_NAME = re.compile(r"(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)", re.IGNORECASE)
PNG_DEPTHS = {0: (1, 2, 4, 8, 16), 2: (8, 16), 3: (1, 2, 4, 8), 4: (8, 16), 6: (8, 16)}
PNG_CHANNELS = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}
ADAM7_PASSES = ((0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4),
                (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2))


def _scanline_sizes(width, height, bits_per_pixel, interlace):
    passes = ADAM7_PASSES if interlace else ((0, 0, 1, 1),)
    for x, y, dx, dy in passes:
        if x >= width:
            continue
        pixels = (width - x + dx - 1) // dx
        for _ in range(y, height, dy):
            yield 1 + (pixels * bits_per_pixel + 7) // 8


def _check_image_data(png, offset, end, scanlines):
    decoder = zlib.decompressobj()
    block_size = 64 * 1024
    remaining = 0
    error = "Cover PNG has damaged image data. Export it again before packaging."

    def check_rows(block):
        nonlocal remaining
        position = 0
        while position < len(block):
            if remaining == 0:
                remaining = next(scanlines, 0)
                if not remaining or block[position] > 4:
                    raise ValueError(error)
            take = min(remaining, len(block) - position)
            remaining -= take
            position += take

    try:
        while offset < end and not decoder.eof:
            length, = struct.unpack_from(">I", png, offset)
            start = offset + 8
            for position in range(start, start + length, block_size):
                pending = png[position:min(position + block_size, start + length)]
                while pending and not decoder.eof:
                    check_rows(decoder.decompress(pending, block_size))
                    pending = decoder.unconsumed_tail
                # The PNG specification permits unused bytes at the end of IDAT.
                if decoder.eof:
                    break
            offset = start + length + 4
        while not decoder.eof:
            block = decoder.decompress(b"", block_size)
            if not block:
                break
            check_rows(block)
    except zlib.error as cause:
        raise ValueError(error) from cause
    if not decoder.eof or remaining or next(scanlines, 0):
        raise ValueError(error)


def _cover_end(png: bytes) -> int:
    if len(png) > LIMIT:
        raise ValueError("Cover PNG exceeds 80 MiB.")
    if not png.startswith(PNG):
        raise ValueError("Cover is not a PNG.")
    offset = len(PNG)
    has_header = has_palette = has_image = image_ended = False
    image_start = image_end = 0
    view = memoryview(png)
    while offset + 12 <= len(png):
        length, name = struct.unpack_from(">I4s", png, offset)
        end = offset + length + 12
        if end > len(png) or name == b"scRd":
            raise ValueError("Use an intact cover PNG without an existing role package.")
        if zlib.crc32(view[offset + 4:end - 4]) != struct.unpack_from(">I", png, end - 4)[0]:
            raise ValueError("Cover PNG failed its checksum. Export it again before packaging.")
        if name == b"IHDR":
            if has_header or length != 13:
                raise ValueError("Cover PNG has an invalid image header.")
            width, height, depth, color, compression, filtering, interlace = struct.unpack_from(">IIBBBBB", png, offset + 8)
            if not 0 < width <= MAX_COVER_DIMENSION or not 0 < height <= MAX_COVER_DIMENSION:
                raise ValueError(f"Cover PNG must be at most {MAX_COVER_DIMENSION} pixels on each side.")
            if depth not in PNG_DEPTHS.get(color, ()) or compression or filtering or interlace > 1:
                raise ValueError("Cover image must be saved as a standard PNG.")
            has_header = True
        elif not has_header:
            raise ValueError("Cover PNG is missing its image header.")
        elif name == b"PLTE":
            if (has_palette or has_image or color in (0, 4) or not 3 <= length <= 768 or length % 3
                    or color == 3 and length // 3 > 1 << depth):
                raise ValueError("Cover PNG has an invalid palette.")
            has_palette = True
        elif name == b"IDAT":
            if image_ended or color == 3 and not has_palette:
                raise ValueError("Cover PNG has image data out of order.")
            if not has_image:
                image_start = offset
                has_image = True
            image_end = end
        elif name == b"IEND":
            if length or end != len(png) or not has_image:
                raise ValueError("Cover PNG has an invalid IEND.")
            _check_image_data(view, image_start, image_end,
                              _scanline_sizes(width, height, depth * PNG_CHANNELS[color], interlace))
            return offset
        elif not name[0] & 0x20:
            raise ValueError("Cover PNG has an unsupported image chunk.")
        image_ended |= has_image and name != b"IDAT"
        offset = end
    raise ValueError("Cover PNG lacks a valid IEND.")


def add_payload(png: bytes, payload: bytes) -> bytes:
    offset = _cover_end(png)
    if not payload or len(png) + len(payload) + 12 > LIMIT:
        raise ValueError("PNG role card exceeds 80 MiB or has no package data.")
    header = b"scRd"
    checksum = zlib.crc32(payload, zlib.crc32(header))
    return b"".join((memoryview(png)[:offset], struct.pack(">I", len(payload)), header, payload,
                     struct.pack(">I", checksum), memoryview(png)[offset:]))


def _version(value, label: str) -> tuple[int, int, int, bool]:
    match = VERSION.fullmatch(value) if isinstance(value, str) else None
    if not match:
        raise ValueError(f"{label} must be a version such as 1.2.3 or v1.2.3-beta.")
    numbers = tuple(int(part) for part in match.groups()[:3])
    if any(part > 2_147_483_647 for part in numbers):
        raise ValueError(f"{label} contains a version component that is too large.")
    return (*numbers, match[4] is None)


def _read_file(path: Path, limit: int) -> bytes:
    with path.open("rb") as source:
        size = os.fstat(source.fileno()).st_size
        if not 0 < size <= limit:
            raise ValueError(f"{path.name} is empty or exceeds its role-card size limit.")
        data = source.read(size + 1)
        if len(data) != size:
            raise ValueError(f"{path.name} changed while being read. Try again after saving it.")
        return data


def _check_manifest(data, game: str) -> None:
    if not isinstance(data, dict) or data.get("has_dll") is not True:
        raise ValueError("The manifest must contain has_dll: true for a managed mod DLL.")
    mod_id = data.get("id")
    if not isinstance(mod_id, str) or not MOD_ID.fullmatch(mod_id) or mod_id.endswith(".") or WINDOWS_DEVICE_NAME.match(mod_id):
        raise ValueError("The manifest needs a valid mod ID usable as a Windows filename.")
    if type(data.get("has_pck", False)) is not bool:
        raise ValueError("The manifest's has_pck field must be true or false.")
    _version(data.get("version"), "Mod version")
    for field in ("name", "author", "description"):
        if data.get(field) is not None and not isinstance(data[field], str):
            raise ValueError(f"The manifest's {field} field must be text.")
    minimum = data.get("min_game_version")
    if minimum is not None and _version(minimum, "Minimum game version") > _version(game, "Target game version"):
        raise ValueError(f"This mod requires STS2 {minimum} or later. The selected game version is {game}.")
    dependencies = data.get("dependencies")
    if dependencies is None:
        return
    if not isinstance(dependencies, list):
        raise ValueError("The manifest's dependencies must be a list.")
    for dependency in dependencies:
        if not isinstance(dependency, dict) or not isinstance(dependency.get("id"), str) or not dependency["id"].strip():
            raise ValueError("Use a mod ID in each dependency object, with min_version when required.")
        if dependency.get("min_version") is not None:
            _version(dependency["min_version"], "Dependency version")


def _check_dll(dll: bytes) -> None:
    message = "The mod DLL must be a managed .NET assembly."
    if len(dll) < 64 or not dll.startswith(b"MZ"):
        raise ValueError(message)
    pe = struct.unpack_from("<I", dll, 60)[0]
    if pe > len(dll) - 26 or dll[pe:pe + 4] != b"PE\0\0":
        raise ValueError(message)
    optional = pe + 24
    size = struct.unpack_from("<H", dll, pe + 20)[0]
    magic = struct.unpack_from("<H", dll, optional)[0]
    directories = {0x10B: 96, 0x20B: 112}.get(magic)
    if directories is None or size < directories + 15 * 8 or optional + size > len(dll):
        raise ValueError(message)
    count = struct.unpack_from("<I", dll, optional + directories - 4)[0]
    address, length = struct.unpack_from("<II", dll, optional + directories + 14 * 8)
    if count <= 14 or address == 0 or length < 72:
        raise ValueError(message)


def _write_atomic(destination: Path, data: bytes) -> None:
    destination.parent.mkdir(parents=True, exist_ok=True)
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(dir=destination.parent, prefix=".charalib-", delete=False) as stream:
            temporary = Path(stream.name)
            stream.write(data)
        temporary.replace(destination)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def pack(manifest: Path, cover: bytes, destination: Path, character: str, after_models: str | None,
         synchronous_run_preload: bool = False, settings_entry: str | None = None,
         description: str | None = None, game: str = DEFAULT_GAME, preview: Path | None = None):
    if game not in SUPPORTED_GAMES:
        raise ValueError(f"Choose a supported STS2 version: {', '.join(SUPPORTED_GAMES)}.")
    manifest_bytes = _read_file(manifest, MANIFEST_LIMIT)
    manifest_data = json.loads(manifest_bytes.decode("utf-8-sig"))
    _check_manifest(manifest_data, game)
    if not character.strip():
        raise ValueError("Provide the full name of the character's CharacterModel class.")
    if after_models and after_models.strip():
        owner, separator, method = after_models.rpartition(".")
        if not separator or not owner.strip() or not method.strip():
            raise ValueError("--after-models needs a qualified method name such as Example.Bootstrap.AfterLoad.")
    files = {"mod.dll": manifest.with_suffix(".dll")}
    if manifest_data.get("has_pck"):
        files["assets.pck"] = manifest.with_suffix(".pck")
    if destination.resolve() in (path.resolve() for path in (manifest, *files.values())):
        raise ValueError("Choose an output filename different from the mod's input files.")
    metadata = {"format": 1, "game": game, "characterType": character, "afterModels": after_models,
                "synchronousRunPreload": synchronous_run_preload, "settingsEntry": settings_entry,
                "description": description}
    metadata_bytes = json.dumps(metadata, ensure_ascii=False).encode("utf-8")
    if len(metadata_bytes) > METADATA_LIMIT:
        raise ValueError("Role-card metadata is too large. Shorten the description.")
    remaining = LIMIT - len(metadata_bytes) - len(manifest_bytes)
    entries = {"card.json": metadata_bytes, "mod.json": manifest_bytes}
    default_preview = manifest.with_suffix(".preview.json")
    preview = preview or (default_preview if default_preview.is_file() else None)
    if preview is not None:
        if destination.resolve() == preview.resolve():
            raise ValueError("Choose an output filename different from the preview JSON.")
        data = _read_file(preview, min(512 * 1024, remaining))
        record = json.loads(data)
        if not isinstance(record, dict) or not isinstance(record.get("cards"), list) or not (
            type(record.get("startingHp")) is int and record["startingHp"] > 0
        ):
            raise ValueError("Use the preview JSON exported by CharaLibApi.ExportPreview.")
        entries["preview.json"] = data
        remaining -= len(data)
    for name, path in files.items():
        data = _read_file(path, remaining)
        remaining -= len(data)
        entries[name] = data
    _check_dll(entries["mod.dll"])
    if "assets.pck" in entries and not entries["assets.pck"].startswith(b"GDPC"):
        raise ValueError("The assets file must be a Godot PCK.")

    payload = io.BytesIO()
    with zipfile.ZipFile(payload, "w", compression=zipfile.ZIP_DEFLATED, allowZip64=False) as archive:
        for name, data in entries.items():
            entry = zipfile.ZipInfo(name)
            entry.compress_type = zipfile.ZIP_DEFLATED
            archive.writestr(entry, data)
    _write_atomic(destination, add_payload(cover, payload.getvalue()))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--manifest", type=Path, required=True, help="Manifest next to same-name DLL/PCK")
    parser.add_argument("--cover", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--character", required=True, help="Full name of the CharacterModel class")
    parser.add_argument("--game", choices=SUPPORTED_GAMES, default=DEFAULT_GAME,
                        help=f"Exact STS2 version used to build the mod (default: {DEFAULT_GAME})")
    parser.add_argument("--after-models", help="Optional package-owned static void method with no arguments")
    parser.add_argument("--synchronous-run-preload", action="store_true",
                        help="Load this character's run assets sequentially on the game thread")
    parser.add_argument("--settings-entry", help="Optional package-owned static void method accepting Godot.Control")
    parser.add_argument("--description", help="Optional description shown in the in-game album")
    parser.add_argument("--preview", type=Path,
                        help="Album details exported by CharaLib (defaults to the manifest's .preview.json sidecar)")
    args = parser.parse_args()
    try:
        if args.cover.resolve() == args.output.resolve():
            raise ValueError("Choose an output filename different from the original cover.")
        pack(args.manifest, _read_file(args.cover, LIMIT), args.output, args.character, args.after_models,
             args.synchronous_run_preload, args.settings_entry, args.description, game=args.game, preview=args.preview)
    except (OSError, ValueError) as error:
        parser.error(str(error))
    print(args.output)


if __name__ == "__main__":
    main()

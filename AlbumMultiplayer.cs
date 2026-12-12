using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Nodes;
using static CharaLib.CharaStyle;

namespace CharaLib;

public struct AlbumRoleLobbyMessage : INetMessage
{
    internal enum Operation : byte { Select, Prepare, Validated, Commit, Loaded, Abort }
    internal sealed record Role(ulong Player, string Id, string Digest);
    internal Operation Kind;
    internal uint Attempt;
    internal string? Value;
    internal Role[]? Roles;

    public bool ShouldBroadcast => false;
    public bool ShouldBuffer => false;
    public LogLevel LogLevel => LogLevel.VeryDebug;
    public NetTransferMode Mode => NetTransferMode.Reliable;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteByte((byte)Kind);
        writer.WriteUInt(Attempt);
        writer.WriteString(Value ?? "");
        writer.WriteByte((byte)(Roles?.Length ?? 0));
        foreach (var role in Roles ?? [])
        {
            writer.WriteULong(role.Player);
            writer.WriteString(role.Id);
            writer.WriteString(role.Digest);
        }
    }

    public void Deserialize(PacketReader reader)
    {
        Kind = (Operation)reader.ReadByte();
        Attempt = reader.ReadUInt();
        Value = reader.ReadString();
        var count = reader.ReadByte();
        if (count > 4 || Value.Length > 512) throw new InvalidDataException("Invalid character selection message.");
        Roles = new Role[count];
        for (var i = 0; i < count; ++i)
        {
            var player = reader.ReadULong();
            var id = reader.ReadString();
            var digest = reader.ReadString();
            if (id.Length is < 1 or > 80 || digest.Length != 64 || !digest.All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid character package reference.");
            Roles[i] = new Role(player, id, digest);
        }
    }
}

[HarmonyPatch]
internal static class AlbumMultiplayer
{
    private static readonly ConditionalWeakTable<StartRunLobby, Party> Parties = new();

    internal static void Attach(StartRunLobby lobby)
    {
        if (!GameCompatibility.Workshop && lobby.NetService.Type.IsMultiplayer()) Parties.GetValue(lobby, static source => new Party(source));
    }

    internal static void Select(StartRunLobby lobby, RuntimeCards.AlbumCard card)
    {
        if (!Parties.TryGetValue(lobby, out var party) || !lobby.NetService.IsConnected)
            throw new InvalidOperationException(Local("角色房间尚未连接。", "The character lobby is not connected yet."));
        party.Select(RuntimeCards.DescribeMultiplayerPackage(card));
    }

    internal static void ClearLocalChoice(StartRunLobby? lobby)
    {
        if (lobby != null && Parties.TryGetValue(lobby, out var party) && party.Local != null) party.Select(null);
    }

    internal static RuntimeCards.AlbumCard? LocalChoice(StartRunLobby? lobby) =>
        lobby != null && Parties.TryGetValue(lobby, out var party) && party.Local is { } choice
            ? RuntimeCards.Album.FirstOrDefault(card => card.Id == choice.Id)
            : null;

    [HarmonyPrefix]
    [HarmonyPatch(typeof(StartRunLobby), "BeginRunForAllPlayers")]
    private static bool PrepareRun(StartRunLobby __instance, string seed, List<ModifierModel> modifiers) =>
        !Parties.TryGetValue(__instance, out var party) || party.Begin(seed, modifiers);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(StartRunLobby), "HandleLobbyBeginRunMessage")]
    private static bool ReceiveNativeStart(StartRunLobby __instance, ulong senderId) =>
        !Parties.TryGetValue(__instance, out var party) || party.AcceptNativeStart(senderId);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(StartRunLobby), nameof(StartRunLobby.CleanUp))]
    private static void CleanUp(StartRunLobby __instance)
    {
        if (!Parties.TryGetValue(__instance, out var party)) return;
        party.Dispose();
        Parties.Remove(__instance);
    }

    private sealed class Party
    {
        private static readonly System.Reflection.MethodInfo Start =
            AccessTools.DeclaredMethod(typeof(StartRunLobby), "BeginRunForAllPlayers");
        private readonly StartRunLobby _lobby;
        private readonly Dictionary<ulong, RuntimeCards.SharedPackage> _choices = new();
        private readonly HashSet<ulong> _waiting = [];
        private AlbumRoleLobbyMessage.Role[] _roles = [];
        private RuntimeCards.MultiplayerLoad? _plan;
        private uint _attempt;
        private bool _committing;
        private bool _finished;
        private string? _seed;
        private List<ModifierModel>? _modifiers;
        private Dictionary<string, CharacterModel>? _models;
        private string? _schema;
        private INetGameService Network => _lobby.NetService;
        private bool IsHost => Network.Type == NetGameType.Host;
        internal RuntimeCards.SharedPackage? Local { get; private set; }

        internal Party(StartRunLobby lobby)
        {
            _lobby = lobby;
            Network.RegisterMessageHandler<AlbumRoleLobbyMessage>(Receive);
            _lobby.PlayerConnected += MembershipChanged;
            _lobby.PlayerDisconnected += MembershipChanged;
        }

        internal void Dispose()
        {
            Network.UnregisterMessageHandler<AlbumRoleLobbyMessage>(Receive);
            _lobby.PlayerConnected -= MembershipChanged;
            _lobby.PlayerDisconnected -= MembershipChanged;
            if (_committing && !_finished) RuntimeCards.RequireRestart();
            _seed = null;
        }

        internal void Select(RuntimeCards.SharedPackage? package)
        {
            if (!Network.IsConnected || _finished) return;
            if (_seed != null || _plan != null)
                throw new InvalidOperationException(Local("房间正在核对角色，请稍候。", "The lobby is checking character packages."));
            if (_lobby.LocalPlayer.isReady) _lobby.SetReady(false);
            Local = package;
            if (IsHost) SetChoice(Network.NetId, package);
            else Network.SendMessage(new AlbumRoleLobbyMessage
            {
                Kind = AlbumRoleLobbyMessage.Operation.Select,
                Roles = package == null ? [] : [new(Network.NetId, package.Id, package.Digest)]
            });
        }

        private void SetChoice(ulong player, RuntimeCards.SharedPackage? package)
        {
            if (package == null) _choices.Remove(player);
            else _choices[player] = package;
        }

        internal bool Begin(string seed, List<ModifierModel> modifiers)
        {
            if (!IsHost || _finished || _choices.Count == 0) return true;
            if (_seed != null) return false;
            _seed = seed;
            _modifiers = modifiers;
            _attempt++;
            _roles = _lobby.Players.Where(player => _choices.ContainsKey(player.id))
                .Select(player => new AlbumRoleLobbyMessage.Role(player.id, _choices[player.id].Id, _choices[player.id].Digest))
                .ToArray();
            try
            {
                _plan = Validate(_roles);
                SetRoomClosed(true);
                WaitForPeers();
                Send(AlbumRoleLobbyMessage.Operation.Prepare, _plan.Signature, _roles);
                var attempt = _attempt;
                if (NGame.Instance?.GetTree() is { } tree)
                    tree.CreateTimer(25).Timeout += () =>
                    {
                        if (_attempt == attempt && _seed != null && !_finished)
                            Abort(Local("等待队友核对或载入角色包超时。", "Timed out waiting for the party to check or load character packages."));
                    };
                if (_waiting.Count == 0) Commit();
            }
            catch (Exception error) { Abort(error.Message); }
            return false;
        }

        internal bool AcceptNativeStart(ulong sender)
        {
            if (IsHost || Network is not NetClientGameService client || sender != client.HostNetId) return false;
            if ((_plan != null || Local != null) && _models == null)
            {
                Reset(Local("房主未完成角色包校验，无法开始。", "The host did not finish validating character packages."));
                return false;
            }
            _finished = true;
            return true;
        }

        private void Receive(AlbumRoleLobbyMessage message, ulong sender)
        {
            if (_finished) return;
            if (IsHost && !_lobby.Players.Any(player => player.id == sender && player.id != Network.NetId)) return;
            if (!IsHost && (Network is not NetClientGameService client || sender != client.HostNetId)) return;
            try
            {
                if (IsHost) ReceiveFromPlayer(message, sender);
                else ReceiveFromHost(message);
            }
            catch (Exception error)
            {
                Log.Warn($"[CharaLib] Multiplayer character negotiation: {error.Message}");
                if (IsHost) Abort(error.Message);
                else
                {
                    Send(AlbumRoleLobbyMessage.Operation.Abort, error.Message);
                    Reset(error.Message);
                }
            }
        }

        private void ReceiveFromPlayer(AlbumRoleLobbyMessage message, ulong sender)
        {
            if (message.Kind == AlbumRoleLobbyMessage.Operation.Select)
            {
                if (message.Roles is [var role] && role.Player == sender)
                    SetChoice(sender, new RuntimeCards.SharedPackage(role.Id, role.Digest));
                else if (message.Roles is []) SetChoice(sender, null);
                else return;
                if (_seed != null) Abort(Local("角色选择已变化，请重新准备。", "A character selection changed. Ready up again."));
                return;
            }
            if (_seed == null || message.Attempt != _attempt || !_waiting.Contains(sender)) return;
            switch (message.Kind)
            {
                case AlbumRoleLobbyMessage.Operation.Validated when !_committing:
                    if (message.Value != _plan!.Signature) throw new InvalidDataException(PartyMismatch());
                    _waiting.Remove(sender);
                    if (_waiting.Count == 0) Commit();
                    break;
                case AlbumRoleLobbyMessage.Operation.Loaded when _committing:
                    if (message.Value != _schema) throw new InvalidDataException(PartyMismatch());
                    _waiting.Remove(sender);
                    if (_waiting.Count == 0) StartNativeRun();
                    break;
                case AlbumRoleLobbyMessage.Operation.Abort:
                    Abort(string.IsNullOrWhiteSpace(message.Value) ? PartyMismatch() : message.Value);
                    break;
            }
        }

        private void ReceiveFromHost(AlbumRoleLobbyMessage message)
        {
            switch (message.Kind)
            {
                case AlbumRoleLobbyMessage.Operation.Prepare when message.Attempt > _attempt && !_committing:
                    _attempt = message.Attempt;
                    _roles = message.Roles ?? [];
                    _plan = Validate(_roles);
                    if (message.Value != _plan.Signature) throw new InvalidDataException(PartyMismatch());
                    Send(AlbumRoleLobbyMessage.Operation.Validated, _plan.Signature);
                    break;
                case AlbumRoleLobbyMessage.Operation.Commit when message.Attempt == _attempt && _plan != null && !_committing:
                    if (message.Value != _plan.Signature) throw new InvalidDataException(PartyMismatch());
                    _committing = true;
                    _models = RuntimeCards.ActivateMultiplayerPackages(_plan);
                    Send(AlbumRoleLobbyMessage.Operation.Loaded, RuntimeCards.MultiplayerModelSchema());
                    break;
                case AlbumRoleLobbyMessage.Operation.Abort when message.Attempt >= _attempt:
                    _attempt = message.Attempt;
                    Reset(message.Value ?? PartyMismatch());
                    break;
            }
        }

        private RuntimeCards.MultiplayerLoad Validate(AlbumRoleLobbyMessage.Role[] roles)
        {
            var players = _lobby.Players.Select(player => player.id).ToHashSet();
            if (roles.Length == 0 || roles.Select(role => role.Player).Distinct().Count() != roles.Length ||
                roles.Any(role => !players.Contains(role.Player)))
                throw new InvalidDataException(PartyMismatch());
            var local = roles.SingleOrDefault(role => role.Player == Network.NetId);
            if (local?.Id != Local?.Id || local?.Digest != Local?.Digest) throw new InvalidDataException(PartyMismatch());
            return RuntimeCards.PrepareMultiplayerPackages(roles.Select(role => new RuntimeCards.SharedPackage(role.Id, role.Digest)));
        }

        private void Commit()
        {
            if (!_lobby.IsAboutToBeginGame())
            {
                Abort(Local("队伍准备状态已变化，请重新准备。", "Party readiness changed. Ready up again."));
                return;
            }
            _committing = true;
            _models = RuntimeCards.ActivateMultiplayerPackages(_plan!);
            _schema = RuntimeCards.MultiplayerModelSchema();
            WaitForPeers();
            Send(AlbumRoleLobbyMessage.Operation.Commit, _plan!.Signature);
            if (_waiting.Count == 0) StartNativeRun();
        }

        private void StartNativeRun()
        {
            if (!_lobby.IsAboutToBeginGame())
            {
                Abort(Local("队伍在角色载入期间发生变化。", "The party changed while the characters were loading."));
                return;
            }
            foreach (var role in _roles)
            {
                var index = _lobby.Players.FindIndex(player => player.id == role.Player);
                var player = _lobby.Players[index];
                player.character = _models![role.Id];
                _lobby.Players[index] = player;
            }
            _finished = true;
            try { Start.Invoke(_lobby, [_seed!, _modifiers!]); }
            catch
            {
                _finished = false;
                throw;
            }
        }

        private void MembershipChanged(StartRunLobbyPlayer player)
        {
            if (!_lobby.Players.Any(member => member.id == player.id)) _choices.Remove(player.id);
            if (IsHost && _seed != null && !_finished) Abort(Local("房间成员已变化，请重新准备。",
                "Party membership changed. Ready up again."));
        }

        private void WaitForPeers()
        {
            _waiting.Clear();
            foreach (var player in _lobby.Players.Where(player => player.id != Network.NetId)) _waiting.Add(player.id);
        }

        private void SetRoomClosed(bool closed)
        {
            if (Network is INetHostGameService host) host.NetHost?.SetHostIsClosed(closed);
        }

        private void Send(AlbumRoleLobbyMessage.Operation kind, string value, AlbumRoleLobbyMessage.Role[]? roles = null)
        {
            if (!Network.IsConnected) return;
            Network.SendMessage(new AlbumRoleLobbyMessage
            {
                Kind = kind,
                Attempt = _attempt,
                Value = value.Length > 512 ? value[..512] : value,
                Roles = roles
            });
        }

        private void Abort(string reason)
        {
            Send(AlbumRoleLobbyMessage.Operation.Abort, reason);
            Reset(reason);
        }

        private void Reset(string reason)
        {
            var restart = _committing;
            _roles = [];
            _waiting.Clear();
            _seed = null;
            _modifiers = null;
            _plan = null;
            _models = null;
            _committing = false;
            if (restart)
            {
                RuntimeCards.RequireRestart();
                reason += "\n" + Local("请重启游戏后再加入房间。", "Restart the game before rejoining.");
                if (Network.IsConnected) Network.Disconnect(NetError.InternalError);
            }
            else if (Network.IsConnected)
            {
                if (IsHost) SetRoomClosed(false);
                if (_lobby.Players.Any(player => player.id == Network.NetId) && _lobby.LocalPlayer.isReady)
                    _lobby.SetReady(false);
            }
            if (NGame.Instance?.MainMenu is { } menu && !CharaDialog.AnyOpen(menu))
                CharaDialog.Message(menu, "AlbumMultiplayerError", Local("联机角色包需要处理", "Check multiplayer character packages"), reason);
        }

        private static string PartyMismatch() => Local("队友的联机角色包或依赖不同。请使用同一版本的角色包。",
            "Selected character packages or their dependencies differ. Use the same packages as the party.");
    }
}

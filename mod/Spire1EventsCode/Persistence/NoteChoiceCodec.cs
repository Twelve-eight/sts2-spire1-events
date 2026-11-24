using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using BaseLib.Abstracts;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;
using Spire1Events.Events;

namespace Spire1Events.Persistence;

/// <summary>A Note-only message; the host validates and explicitly forwards the owner's message.</summary>
public sealed class NoteChoiceMessage : ICustomMessage
{
    internal Guid RunId;
    internal ulong OwnerId;
    internal uint[] Choices = Array.Empty<uint>();
    internal string? Payload;
    internal int PayloadBytes;

    public bool ShouldBroadcast => false;

    public void Serialize(PacketWriter writer)
    {
        NoteChoiceCodec.ValidateChoices(Choices);
        if (RunId == Guid.Empty)
            throw new InvalidDataException("The note choice has no source run.");
        writer.WriteBytes(RunId.ToByteArray(), 16);
        writer.WriteULong(OwnerId);
        foreach (uint choice in Choices)
            writer.WriteUInt(choice);
        writer.WriteBool(Payload != null);
        if (Payload != null)
        {
            byte[] bytes = NoteChoiceCodec.Encode(Payload);
            writer.WriteInt(bytes.Length);
            writer.WriteBytes(bytes, bytes.Length);
        }
    }

    public void Deserialize(PacketReader reader)
    {
        byte[] run = new byte[16];
        reader.ReadBytes(run, run.Length);
        RunId = new Guid(run);
        OwnerId = reader.ReadULong();
        Choices = new uint[NoteChoiceCodec.ChoiceCount];
        for (int i = 0; i < Choices.Length; i++)
            Choices[i] = reader.ReadUInt();
        NoteChoiceCodec.ValidateChoices(Choices);
        if (RunId == Guid.Empty)
            throw new InvalidDataException("The note choice has no source run.");
        if (!reader.ReadBool())
            return;
        int length = reader.ReadInt();
        long remaining = (long)reader.Buffer.Length * 8 - reader.BitPosition;
        if (length <= 0 || length > NoteChoiceCodec.MaximumBytes || (long)length * 8 > remaining)
            throw new InvalidDataException("The note choice payload length is invalid.");
        var bytes = new byte[length];
        reader.ReadBytes(bytes, length);
        Payload = NoteChoiceCodec.Decode(bytes);
        PayloadBytes = length;
    }

    public void HandleMessage(ulong senderId) => NoteChoiceCodec.Accept(this, senderId);
}

/// <summary>Preserves native event selection semantics while binding a Note option to its owner.</summary>
public sealed class NoteOptionMessage : ICustomMessage
{
    internal Guid RunId;
    internal ulong OwnerId;
    internal uint Sequence;
    internal int OptionIndex;
    internal RunLocation Location;
    public bool ShouldBroadcast => false;

    public void Serialize(PacketWriter writer)
    {
        if (RunId == Guid.Empty || OptionIndex < 0)
            throw new InvalidDataException("The note option has an invalid source or index.");
        writer.WriteBytes(RunId.ToByteArray(), 16);
        writer.WriteULong(OwnerId);
        writer.WriteUInt(Sequence);
        writer.WriteInt(OptionIndex);
        writer.Write(Location);
    }

    public void Deserialize(PacketReader reader)
    {
        var bytes = new byte[16];
        reader.ReadBytes(bytes, bytes.Length);
        RunId = new Guid(bytes);
        OwnerId = reader.ReadULong();
        Sequence = reader.ReadUInt();
        OptionIndex = reader.ReadInt();
        Location = reader.Read<RunLocation>();
        if (RunId == Guid.Empty || OptionIndex < 0)
            throw new InvalidDataException("The note option has an invalid source or index.");
    }

    public void HandleMessage(ulong senderId) => NoteChoiceCodec.AcceptOption(this, senderId);
}

/// <summary>Reserves native IDs deterministically and sends Note payloads in a dedicated envelope.</summary>
internal static class NoteChoiceCodec
{
    internal const int MaximumBytes = 256 * 1024;
    internal const int ChoiceCount = 17;
    private const int MaxPendingMessages = 128;
    private const int MaxPendingBytes = 8 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly object Gate = new();
    private static readonly Dictionary<(ulong Owner, uint First), NoteChoiceMessage> Pending = new();
    private static readonly Dictionary<(ulong Owner, uint First), TaskCompletionSource<NoteChoiceMessage>> Waiters = new();
    private static readonly HashSet<(Guid Run, ulong Owner, uint First)> Seen = new();
    private static readonly HashSet<(Guid Run, ulong Owner, uint First)> Sent = new();
    private static readonly Dictionary<(Guid Run, ulong Owner, RunLocation Location), uint> OptionSent = new();
    private static readonly Dictionary<(Guid Run, ulong Owner, RunLocation Location), uint> OptionNext = new();
    private static readonly Dictionary<(Guid Run, ulong Owner, RunLocation Location), Task> OptionRunning = new();
    private static readonly Dictionary<(Guid Run, ulong Owner, RunLocation Location, uint Sequence), NoteOptionMessage> Options = new();
    private static readonly MethodInfo ChooseOption = AccessTools.Method(typeof(EventSynchronizer), "ChooseOptionForEvent")
        ?? throw new MissingMethodException(typeof(EventSynchronizer).FullName, "ChooseOptionForEvent");
    private static readonly FieldInfo PendingOptionTasks = typeof(EventSynchronizer).GetField("_pendingOptionTasks",
        BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("The native event option task list is unavailable.");
    private static int _pendingBytes;

    /// <summary>Observes the entire fixed run roster for the lifetime of a Note exchange.</summary>
    internal sealed class ParticipantGuard : IDisposable
    {
        private readonly IRunState _run;
        private readonly INetGameService _service;
        private readonly RunLobby? _lobby;
        private readonly INetHostGameService? _host;
        private readonly bool _identityOnly;
        private readonly HashSet<ulong> _roster = new();
        private readonly TaskCompletionSource<bool> _failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _disposed;

        internal Task Failure => _failed.Task;

        internal ParticipantGuard(IRunState run, ulong? identityHost = null)
        {
            _run = run;
            var manager = RunManager.Instance;
            _service = manager.NetService ?? throw new IOException("The note network service is missing.");
            _lobby = manager.RunLobby;
            _host = _service as INetHostGameService;
            foreach (Player player in run.Players)
                if (!_roster.Add(player.NetId))
                    throw new InvalidDataException("The note run has duplicate participants.");
            if (_roster.Count == 0)
                throw new InvalidDataException("The note run has no participants.");
            _identityOnly = identityHost.HasValue;
            if (_identityOnly)
            {
                if (_service is not INetClientGameService client || !client.IsConnected || client.NetClient == null ||
                    client.NetClient.HostNetId != identityHost || !_roster.Contains(identityHost!.Value) ||
                    !_roster.Contains(_service.NetId))
                    throw new IOException("The note identity host is not connected to the source run.");
                ulong localId = _service.NetId;
                _roster.RemoveWhere(id => id != localId && id != identityHost.Value);
            }

            // Subscribe before looking at mutable connection and lobby state. A disconnect observed
            // during that inspection permanently invalidates this guard, even after a reconnect.
            _service.Disconnected += OnDisconnected;
            if (_lobby != null)
                _lobby.RemotePlayerDisconnected += OnPeerDisconnected;
            if (_host != null)
                _host.ClientDisconnected += OnHostPeerDisconnected;
            try { RequireConnected(); }
            catch { Dispose(); throw; }
        }

        private void OnDisconnected(NetErrorInfo _) => _failed.TrySetResult(true);
        private void OnPeerDisconnected(ulong id)
        {
            if (_roster.Contains(id))
                _failed.TrySetResult(true);
        }
        private void OnHostPeerDisconnected(ulong id, NetErrorInfo _) => OnPeerDisconnected(id);

        internal void RequireConnected()
        {
            var manager = RunManager.Instance;
            bool connected = !_disposed && !_failed.Task.IsCompleted &&
                ReferenceEquals(manager.State, _run) && ReferenceEquals(manager.NetService, _service) &&
                _service.IsConnected;
            if (connected && _service.Type == NetGameType.Singleplayer)
                connected = _roster.Count == 1 && _roster.Contains(_service.NetId);
            else if (connected && _service.Type is NetGameType.Host or NetGameType.Client)
            {
                connected = _lobby != null && ReferenceEquals(manager.RunLobby, _lobby) && _roster.Contains(_service.NetId);
                if (connected)
                {
                    var online = new HashSet<ulong>();
                    foreach (RunLobbyPlayer player in _lobby!.Players)
                        if (!online.Add(player.id))
                            connected = false;
                    connected &= _identityOnly ? online.IsSupersetOf(_roster) : online.SetEquals(_roster);
                }
                if (connected && _host != null)
                {
                    var ready = new HashSet<ulong> { _service.NetId };
                    foreach (NetClientData peer in _host.ConnectedPeers)
                        if (peer.readyForBroadcasting)
                            ready.Add(peer.peerId);
                    connected = ready.SetEquals(_roster);
                }
                if (connected && _service is INetClientGameService client)
                    connected = client.NetClient != null && client.NetClient.IsConnected && _roster.Contains(client.NetClient.HostNetId);
            }
            else
                connected = false;
            if (!connected || _failed.Task.IsCompleted)
            {
                _failed.TrySetResult(true);
                throw new IOException("A participant disconnected during the note exchange.");
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _service.Disconnected -= OnDisconnected;
            if (_lobby != null)
                _lobby.RemotePlayerDisconnected -= OnPeerDisconnected;
            if (_host != null)
                _host.ClientDisconnected -= OnHostPeerDisconnected;
            _failed.TrySetResult(true);
        }
    }

    internal static ParticipantGuard WatchParticipants(IRunState run) => new(run);

    internal static byte[] Encode(string value)
    {
        byte[] bytes = StrictUtf8.GetBytes(value);
        if (bytes.Length == 0 || bytes.Length > MaximumBytes)
            throw new InvalidDataException("The note choice payload is empty or too large.");
        return bytes;
    }

    internal static string Decode(byte[] bytes) => StrictUtf8.GetString(bytes);

    internal static uint[] Reserve(PlayerChoiceSynchronizer sync, Player sender)
    {
        var choices = new uint[ChoiceCount];
        for (int i = 0; i < choices.Length; i++)
            choices[i] = sync.ReserveChoiceId(sender);
        return choices;
    }

    internal static void Send(PlayerChoiceSynchronizer sync, Player sender, uint[] choices, string? json)
    {
        ValidateChoices(choices);
        if (json != null && (StrictUtf8.GetByteCount(json) is 0 or > MaximumBytes))
            throw new InvalidDataException("The note choice payload is empty or too large.");
        var service = RunManager.Instance.NetService;
        if (service.NetId != sender.NetId)
            throw new InvalidOperationException("Only the note choice owner may send it.");
        if (service.Type == NetGameType.Singleplayer)
            return;
        if (!ReferenceEquals(sender.RunState.GetPlayer(sender.NetId), sender))
            throw new InvalidOperationException("The note choice owner is not in the source run.");
        Guid runId = NoteRunReceipt.GetRunId(sender.RunState)
            ?? throw new InvalidOperationException("The note choice source run is not identified.");
        if (runId == Guid.Empty || !service.IsConnected)
            throw new InvalidOperationException("The note choice source is not connected.");
        lock (Gate)
            if (!Sent.Add((runId, sender.NetId, choices[0])))
                throw new InvalidOperationException("The note choice was already sent.");
        service.SendMessage(new CustomMessageWrapper
        {
            Message = new NoteChoiceMessage { RunId = runId, OwnerId = sender.NetId, Choices = choices, Payload = json }
        });
    }

    internal static Task<string?> Receive(PlayerChoiceSynchronizer sync, Player sender, uint[] choices) =>
        ReceiveCore(sync, sender, choices, identityOnly: false);

    internal static Task<string?> ReceiveIdentity(PlayerChoiceSynchronizer sync, Player sender, uint[] choices) =>
        ReceiveCore(sync, sender, choices, identityOnly: true);

    private static async Task<string?> ReceiveCore(PlayerChoiceSynchronizer sync, Player sender, uint[] choices, bool identityOnly)
    {
        ValidateChoices(choices);
        using ParticipantGuard participants = identityOnly ? new ParticipantGuard(sender.RunState, sender.NetId) : WatchParticipants(sender.RunState);
        if (!ReferenceEquals(sender.RunState.GetPlayer(sender.NetId), sender))
            throw new InvalidOperationException("The note choice owner is not in the source run.");
        var key = (sender.NetId, choices[0]);
        NoteChoiceMessage? message = null;
        TaskCompletionSource<NoteChoiceMessage>? waiter = null;
        try
        {
            lock (Gate)
            {
                if (Pending.Remove(key, out message))
                    _pendingBytes -= message.PayloadBytes;
                else
                {
                    waiter = new TaskCompletionSource<NoteChoiceMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!Waiters.TryAdd(key, waiter))
                        throw new InvalidOperationException("The note choice is already awaited.");
                }
            }
            if (waiter != null)
            {
                await Task.WhenAny(waiter.Task, participants.Failure);
                participants.RequireConnected();
                message = await waiter.Task;
            }
            participants.RequireConnected();
            if (message == null || message.OwnerId != sender.NetId || message.Choices.Length != choices.Length)
                throw new InvalidDataException("The note choice does not match its owner.");
            for (int i = 0; i < choices.Length; i++)
                if (message.Choices[i] != choices[i])
                    throw new InvalidDataException("The note choice does not match its reserved IDs.");
            Guid? runId = NoteRunReceipt.GetRunId(sender.RunState);
            if (runId.HasValue ? runId.Value != message.RunId :
                sender.NetId != NoteRunIdentity.HostPlayer(sender.RunState).NetId || message.Payload != message.RunId.ToString("N"))
                throw new InvalidDataException("The note choice belongs to a different source run.");
            participants.RequireConnected();
            return message.Payload;
        }
        finally
        {
            if (waiter != null)
                lock (Gate)
                    if (Waiters.TryGetValue(key, out var current) && ReferenceEquals(current, waiter))
                        Waiters.Remove(key);
        }
    }

    internal static bool IsReadyPeer(INetGameService service, ulong peerId)
    {
        if (service is not INetHostGameService host)
            return false;
        foreach (NetClientData peer in host.ConnectedPeers)
            if (peer.peerId == peerId && peer.readyForBroadcasting)
                return true;
        return false;
    }

    internal static void Accept(NoteChoiceMessage message, ulong senderId)
    {
        var service = RunManager.Instance.NetService;
        if (!service.IsConnected || message.RunId == Guid.Empty)
            throw new InvalidDataException("The note choice arrived outside a connected run.");
        if (service.Type == NetGameType.Host)
        {
            if (senderId != message.OwnerId || !IsReadyPeer(service, senderId))
                throw new InvalidDataException("The note choice sender is not a connected owner.");
        }
        else if (service is not INetClientGameService client || client.NetClient == null ||
            !client.NetClient.IsConnected || senderId != client.NetClient.HostNetId)
            throw new InvalidDataException("The note choice was not forwarded by the host.");
        var currentRun = RunManager.Instance.State;
        Guid? currentId = currentRun == null ? null : NoteRunReceipt.GetRunId(currentRun);
        if (currentRun != null && currentRun.GetPlayer(message.OwnerId) == null)
            throw new InvalidDataException("The note choice owner is not in the current run.");
        if (currentId.HasValue && currentId.Value != message.RunId)
            throw new InvalidDataException("The note choice belongs to a different source run.");
        ValidateChoices(message.Choices);
        var key = (message.OwnerId, message.Choices[0]);
        TaskCompletionSource<NoteChoiceMessage>? waiter;
        lock (Gate)
        {
            if (!Seen.Add((message.RunId, message.OwnerId, message.Choices[0])))
                throw new InvalidDataException("The note choice is a replay.");
            if (Waiters.Remove(key, out waiter))
            {
                // The waiting task receives the complete message after the lock is released.
            }
            else
            {
                if (Pending.ContainsKey(key) || Pending.Count >= MaxPendingMessages ||
                    _pendingBytes + message.PayloadBytes > MaxPendingBytes)
                    throw new InvalidDataException("The early note choice buffer is full or ambiguous.");
                Pending.Add(key, message);
                _pendingBytes += message.PayloadBytes;
            }
        }
        if (service is NetHostGameService host)
            foreach (NetClientData peer in host.ConnectedPeers)
                if (peer.peerId != message.OwnerId && peer.readyForBroadcasting)
                    host.SendMessage(new CustomMessageWrapper { Message = message }, peer.peerId);
        waiter?.TrySetResult(message);
    }

    internal static void AcceptOption(NoteOptionMessage message, ulong senderId)
    {
        var service = RunManager.Instance.NetService;
        if (!service.IsConnected || message.RunId == Guid.Empty || message.OptionIndex < 0)
            throw new InvalidDataException("The note option arrived outside a connected run.");
        if (service.Type == NetGameType.Host)
        {
            if (senderId != message.OwnerId || !IsReadyPeer(service, senderId))
                throw new InvalidDataException("The note option sender is not a connected owner.");
        }
        else if (service is not INetClientGameService client || client.NetClient == null ||
            !client.NetClient.IsConnected || senderId != client.NetClient.HostNetId)
            throw new InvalidDataException("The note option was not forwarded by the host.");
        var run = RunManager.Instance.State;
        Guid? currentRun = run == null ? null : NoteRunReceipt.GetRunId(run);
        if (run != null && run.GetPlayer(message.OwnerId) == null)
            throw new InvalidDataException("The note option owner is not in the current run.");
        if (currentRun.HasValue && currentRun.Value != message.RunId)
            throw new InvalidDataException("The note option belongs to a different source run.");
        var stream = (message.RunId, message.OwnerId, message.Location);
        var key = (message.RunId, message.OwnerId, message.Location, message.Sequence);
        lock (Gate)
        {
            OptionNext.TryGetValue(stream, out uint next);
            if (message.Sequence < next || message.Sequence - next >= MaxPendingMessages ||
                Options.Count >= MaxPendingMessages || !Options.TryAdd(key, message))
                throw new InvalidDataException("The note option is a replay or exceeds the early-message buffer.");
        }
        if (service is NetHostGameService host)
            foreach (NetClientData peer in host.ConnectedPeers)
                if (peer.peerId != message.OwnerId && peer.readyForBroadcasting)
                    host.SendMessage(new CustomMessageWrapper { Message = message }, peer.peerId);
        DispatchOptions();
    }

    private static void DispatchOptions()
    {
        var manager = RunManager.Instance;
        var run = manager.State;
        var synchronizer = manager.EventSynchronizer;
        var buffer = manager.RunLocationTargetedBuffer;
        if (run == null || synchronizer == null || buffer == null || !IsNoteEventActive() ||
            synchronizer.Events.Count != run.Players.Count || buffer.CurrentLocation != run.RunLocation)
            return;
        Guid? currentRun = NoteRunReceipt.GetRunId(run);
        if (!currentRun.HasValue)
            return;
        foreach (Player owner in run.Players)
        {
            (Guid Run, ulong Owner, RunLocation Location) stream = (currentRun.Value, owner.NetId, run.RunLocation);
            while (true)
            {
                NoteOptionMessage? option;
                lock (Gate)
                {
                    if (OptionRunning.TryGetValue(stream, out Task? previous) && !previous.IsCompletedSuccessfully)
                        break;
                    OptionNext.TryGetValue(stream, out uint next);
                    if (!Options.Remove((stream.Run, stream.Owner, stream.Location, next), out option))
                        break;
                    OptionNext[stream] = checked(next + 1);
                }
                if (synchronizer.GetEventForPlayer(owner) is not NoteForYourself)
                    throw new InvalidDataException("The note option targets a different event.");
                ChooseOption.Invoke(synchronizer, new object[] { owner, option.OptionIndex });
                var tasks = PendingOptionTasks.GetValue(synchronizer) as List<Task>
                    ?? throw new InvalidOperationException("The native event option task list has an invalid type.");
                if (tasks.Count == 0)
                    throw new InvalidOperationException("The native event option did not start a task.");
                Task running = tasks[tasks.Count - 1];
                lock (Gate)
                    OptionRunning[stream] = running;
                if (!running.IsCompleted)
                {
                    ResumeOptions(running);
                    break;
                }
            }
        }
    }

    private static async void ResumeOptions(Task previous)
    {
        try
        {
            await previous;
            DispatchOptions();
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"Could not resume buffered note options: {ex}");
        }
    }

    [HarmonyPatch(typeof(EventSynchronizer), nameof(EventSynchronizer.ChooseLocalOption))]
    private static class SendNoteOption
    {
        private static bool Prefix(EventSynchronizer __instance, int index)
        {
            var manager = RunManager.Instance;
            var service = manager.NetService;
            if (!IsNoteEventActive() || service.Type == NetGameType.Singleplayer)
                return true;
            if (index < 0 || !service.IsConnected || __instance.IsShared)
                throw new InvalidOperationException("The note option cannot be selected in this session.");
            IRunState run = manager.State ?? throw new InvalidOperationException("The note run is missing.");
            Player owner = run.GetPlayer(service.NetId) ?? throw new InvalidOperationException("The note owner is missing.");
            Guid runId = NoteRunIdentity.RequireCurrent(run);
            RunLocation location = run.RunLocation;
            uint sequence;
            lock (Gate)
            {
                var stream = (runId, owner.NetId, location);
                OptionSent.TryGetValue(stream, out sequence);
                OptionSent[stream] = checked(sequence + 1);
            }
            ChooseOption.Invoke(__instance, new object[] { owner, index });
            service.SendMessage(new CustomMessageWrapper
            {
                Message = new NoteOptionMessage { RunId = runId, OwnerId = owner.NetId,
                    Location = location, Sequence = sequence, OptionIndex = index }
            });
            return false;
        }
    }

    [HarmonyPatch(typeof(RunLocationTargetedMessageBuffer), nameof(RunLocationTargetedMessageBuffer.OnLocationChanged))]
    private static class DispatchOnLocation
    {
        private static void Postfix() => DispatchOptions();
    }

    [HarmonyPatch(typeof(EventSynchronizer), nameof(EventSynchronizer.BeginEvent))]
    private static class PrepareNoteOptions
    {
        private static void Prefix(MegaCrit.Sts2.Core.Models.EventModel canonicalEvent)
        {
            if (canonicalEvent is not NoteForYourself)
                return;
            var manager = RunManager.Instance;
            var service = manager.NetService;
            if (service == null || service.Type is not (NetGameType.Host or NetGameType.Client))
                return;
            RunLocation location = (manager.State ?? throw new InvalidOperationException("The note run is missing.")).RunLocation;
            var targeted = manager.RunLocationTargetedBuffer
                ?? throw new InvalidOperationException("The run location buffer is missing.");
            var waiting = typeof(RunLocationTargetedMessageBuffer).GetField("_messagesWaitingOnLocationChange",
                BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(targeted) as IList
                ?? throw new InvalidOperationException("The run location message queue is unavailable.");
            for (int i = waiting.Count - 1; i >= 0; i--)
            {
                object item = waiting[i]!;
                object? message = item.GetType().GetField("message")?.GetValue(item);
                if (message is OptionIndexChosenMessage option && option.type == OptionIndexType.Event && option.location == location)
                    waiting.RemoveAt(i);
            }
            object bus = service.GetType().GetField("_messageBus", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(service)
                ?? throw new InvalidOperationException("The native message bus is unavailable.");
            var buffered = typeof(NetMessageBus).GetField("_bufferedMessages", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(bus)
                as IList ?? throw new InvalidOperationException("The native message buffer is unavailable.");
            for (int i = buffered.Count - 1; i >= 0; i--)
                if (buffered[i] is ValueTuple<INetMessage, ulong> entry &&
                    entry.Item1 is OptionIndexChosenMessage option && option.type == OptionIndexType.Event && option.location == location)
                    buffered.RemoveAt(i);
        }

        private static void Postfix() => DispatchOptions();
    }

    internal static void ValidateChoices(uint[] choices)
    {
        if (choices == null || choices.Length != ChoiceCount)
            throw new ArgumentException("The note message must contain its reserved choice IDs.", nameof(choices));
        for (int i = 1; i < choices.Length; i++)
            if (choices[i] != choices[i - 1] + 1 || choices[i] == 0)
                throw new InvalidDataException("The note choice IDs are not a contiguous reservation.");
    }

    private static bool PermitPacket(ulong physicalSender, byte[] packet, ulong? hostId)
    {
        if (packet.Length < 10 || packet[0] != MessageTypes.TypeToId<OptionIndexChosenMessage>())
            return true;
        var reader = new PacketReader();
        reader.Reset(packet);
        reader.ReadByte();
        reader.ReadULong();
        return reader.ReadEnum<OptionIndexType>() != OptionIndexType.Event || !IsNoteEventActive();
    }

    private static bool IsNoteEventActive()
    {
        var synchronizer = RunManager.Instance.EventSynchronizer;
        if (synchronizer == null)
            return false;
        foreach (var evt in synchronizer.Events)
            if (evt is NoteForYourself)
                return true;
        return false;
    }

    internal static bool PermitHostPacket(ulong physicalSender, byte[] packet) =>
        PermitPacket(physicalSender, packet, hostId: null);

    internal static bool PermitClientPacket(ulong physicalSender, byte[] packet, ulong hostId) =>
        PermitPacket(physicalSender, packet, hostId);

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.CleanUp))]
    private static class ClearChoices
    {
        private static void Postfix(RunManager __instance)
        {
            if (__instance.State != null)
                return;
            lock (Gate)
            {
                foreach (var waiter in Waiters.Values)
                    waiter.TrySetException(new IOException("The note source run ended."));
                Waiters.Clear();
                Pending.Clear();
                Seen.Clear();
                Sent.Clear();
                OptionSent.Clear();
                OptionNext.Clear();
                OptionRunning.Clear();
                Options.Clear();
                _pendingBytes = 0;
            }
        }
    }
}

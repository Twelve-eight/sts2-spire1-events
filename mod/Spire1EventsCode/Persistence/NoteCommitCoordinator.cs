using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Text;
using BaseLib.Abstracts;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Ftue;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Spire1Events.Persistence;

/// <summary>
/// A saved-run acknowledgement is never broadcast. The host produces it only for the exact
/// transaction and deck contained in a successfully written run snapshot.
/// </summary>
public sealed class NoteCommitAcknowledgement : ICustomMessage
{
    private const byte WrittenStage = 1;
    private const byte AbortedStage = 2;
    public Guid RunId { get; set; }
    public Guid TransactionId { get; set; }
    public ulong OwnerId { get; set; }
    public byte Stage { get; set; }
    public Guid RecoveryRequestId { get; set; }

    public bool ShouldBroadcast => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteBytes(RunId.ToByteArray(), 16);
        writer.WriteBytes(TransactionId.ToByteArray(), 16);
        writer.WriteULong(OwnerId);
        writer.WriteByte(Stage);
        writer.WriteBytes(RecoveryRequestId.ToByteArray(), 16);
    }

    public void Deserialize(PacketReader reader)
    {
        byte[] bytes = new byte[16];
        reader.ReadBytes(bytes, bytes.Length);
        RunId = new Guid(bytes);
        reader.ReadBytes(bytes, bytes.Length);
        TransactionId = new Guid(bytes);
        OwnerId = reader.ReadULong();
        Stage = reader.ReadByte();
        reader.ReadBytes(bytes, bytes.Length);
        RecoveryRequestId = new Guid(bytes);
    }

    public void HandleMessage(ulong senderId) => NoteCommitCoordinator.Accept(this, senderId);

    internal static NoteCommitAcknowledgement For(Guid runId, Guid transactionId, ulong ownerId, Guid recoveryRequestId = default) => new()
    {
        RunId = runId,
        TransactionId = transactionId,
        OwnerId = ownerId,
        Stage = WrittenStage,
        RecoveryRequestId = recoveryRequestId,
    };

    internal bool IsWritten => Stage == WrittenStage;
    internal bool IsAborted => Stage == AbortedStage;

    internal static NoteCommitAcknowledgement ForAbort(Guid runId, Guid transactionId, ulong ownerId, Guid recoveryRequestId) => new()
    {
        RunId = runId,
        TransactionId = transactionId,
        OwnerId = ownerId,
        Stage = AbortedStage,
        RecoveryRequestId = recoveryRequestId,
    };
}
/// <summary>Host confirmation for non-owners after the matching run snapshot was written.</summary>
public sealed class NoteCommitNotice : ICustomMessage
{
    public Guid RunId { get; set; }
    public Guid TransactionId { get; set; }
    public ulong OwnerId { get; set; }
    public bool ShouldBroadcast => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteBytes(RunId.ToByteArray(), 16);
        writer.WriteBytes(TransactionId.ToByteArray(), 16);
        writer.WriteULong(OwnerId);
    }

    public void Deserialize(PacketReader reader)
    {
        var bytes = new byte[16];
        reader.ReadBytes(bytes, bytes.Length);
        RunId = new Guid(bytes);
        reader.ReadBytes(bytes, bytes.Length);
        TransactionId = new Guid(bytes);
        OwnerId = reader.ReadULong();
        if (RunId == Guid.Empty || TransactionId == Guid.Empty)
            throw new InvalidDataException("The note completion notice has an invalid identity.");
    }

    public void HandleMessage(ulong senderId) => NoteCommitCoordinator.AcceptNotice(this, senderId);
}


/// <summary>Asks the host to recheck its current primary save for a pending owner transaction.</summary>
public sealed class NoteRecoveryRequest : ICustomMessage
{
    public Guid RunId { get; set; }
    public Guid TransactionId { get; set; }
    public ulong OwnerId { get; set; }
    public Guid RequestId { get; set; }
    public string SourceBeforeSha256 { get; set; } = "";
    public int SourceProfileId { get; set; }
    public string SourcePath { get; set; } = "";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal const int MaximumSourcePathBytes = 4096;
    public bool ShouldBroadcast => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteBytes(RunId.ToByteArray(), 16);
        writer.WriteBytes(TransactionId.ToByteArray(), 16);
        writer.WriteULong(OwnerId);
        writer.WriteBytes(RequestId.ToByteArray(), 16);
        if (RunId == Guid.Empty || TransactionId == Guid.Empty || RequestId == Guid.Empty || SourceProfileId < 0 ||
            SourceBeforeSha256.Length != 64 || string.IsNullOrWhiteSpace(SourcePath) || SourcePath.Length > 1024)
            throw new InvalidDataException("The note recovery request has invalid source evidence.");
        byte[] digest = Convert.FromHexString(SourceBeforeSha256);
        if (Convert.ToHexString(digest) != SourceBeforeSha256)
            throw new InvalidDataException("The note recovery digest is not canonical.");
        byte[] path = StrictUtf8.GetBytes(SourcePath);
        if (path.Length == 0 || path.Length > MaximumSourcePathBytes)
            throw new InvalidDataException("The note recovery path is too long.");
        writer.WriteBytes(digest, digest.Length);
        writer.WriteInt(SourceProfileId);
        writer.WriteInt(path.Length);
        writer.WriteBytes(path, path.Length);
    }

    public void Deserialize(PacketReader reader)
    {
        var bytes = new byte[16];
        reader.ReadBytes(bytes, bytes.Length);
        RunId = new Guid(bytes);
        reader.ReadBytes(bytes, bytes.Length);
        TransactionId = new Guid(bytes);
        OwnerId = reader.ReadULong();
        reader.ReadBytes(bytes, bytes.Length);
        RequestId = new Guid(bytes);
        var digest = new byte[32];
        reader.ReadBytes(digest, digest.Length);
        SourceBeforeSha256 = Convert.ToHexString(digest);
        SourceProfileId = reader.ReadInt();
        int pathLength = reader.ReadInt();
        long remaining = (long)reader.Buffer.Length * 8 - reader.BitPosition;
        if (SourceProfileId < 0 || pathLength <= 0 || pathLength > MaximumSourcePathBytes || (long)pathLength * 8 > remaining)
            throw new InvalidDataException("The note recovery source evidence is invalid.");
        var path = new byte[pathLength];
        reader.ReadBytes(path, path.Length);
        SourcePath = StrictUtf8.GetString(path);
        if (SourcePath.Length > 1024 || string.IsNullOrWhiteSpace(SourcePath))
            throw new InvalidDataException("The note recovery source path is invalid.");
        if (RunId == Guid.Empty || TransactionId == Guid.Empty || RequestId == Guid.Empty)
            throw new InvalidDataException("The note recovery request has an invalid identity.");
    }

    public void HandleMessage(ulong senderId) => NoteCommitCoordinator.RecheckRecovery(this, senderId);

}

/// <summary>Durably reports an owner's resolved slot and acknowledges the host's recorded proof.</summary>
public sealed class NoteOwnerResolution : ICustomMessage
{
    public NoteRecoveryRequest Source { get; } = new();
    public byte Stage { get; set; }
    public bool IsAcknowledgement { get; set; }
    public bool ShouldBroadcast => false;

    public void Serialize(PacketWriter writer)
    {
        if (Source.OwnerId == 0 || Source.RequestId != Source.TransactionId || Stage is not (1 or 2))
            throw new InvalidDataException("The note owner resolution has an invalid identity or stage.");
        Source.Serialize(writer);
        writer.WriteByte(Stage);
        writer.WriteByte(IsAcknowledgement ? (byte)1 : (byte)0);
    }

    public void Deserialize(PacketReader reader)
    {
        Source.Deserialize(reader);
        Stage = reader.ReadByte();
        byte acknowledgement = reader.ReadByte();
        if (Source.OwnerId == 0 || Source.RequestId != Source.TransactionId || Stage is not (1 or 2) || acknowledgement > 1)
            throw new InvalidDataException("The note owner resolution has an invalid identity or stage.");
        IsAcknowledgement = acknowledgement == 1;
    }

    public void HandleMessage(ulong senderId) =>
        throw new InvalidDataException("A note owner resolution must enter through the physical network service.");
}

internal static class NoteCommitCoordinator
{
    private sealed class Watch
    {
        internal required Guid RunId;
        internal required Guid TransactionId;
        internal required ulong OwnerId;
        internal NoteSlotStore? LocalStore;
        internal bool Ready;
        internal NotePendingExchange? RecoveryEvidence;
        internal Guid RecoveryRequestId;
        internal NoteCommitAcknowledgement? PendingAcknowledgement;
        internal bool PendingNotice;
    }

    private static readonly Dictionary<Guid, Watch> Watches = new();
    private static bool _initialized;
    private sealed class ResolutionRetry
    {
        internal bool Active;
        internal long NextAttempt;
        internal int NextIndex;
    }

    private static readonly ConditionalWeakTable<NetClientGameService, ResolutionRetry> ResolutionRetries = new();

    internal static void RetryOwnerResolutions() => RetryOwnerResolutions(RunManager.Instance.NetService);

    internal static void RetryOwnerResolutions(INetGameService? service)
    {
        if (service is not NetClientGameService client)
            return;
        if (!client.IsConnected || client.NetClient == null || !client.NetClient.IsConnected)
        {
            if (ResolutionRetries.TryGetValue(client, out ResolutionRetry? stopped))
                stopped.Active = false;
            return;
        }
        ResolutionRetry retry = ResolutionRetries.GetValue(client, static _ => new ResolutionRetry());
        retry.NextAttempt = Environment.TickCount64 + 5000;
        try
        {
            IReadOnlyList<NoteResolutionOutbox> pendingItems = NoteRecovery.CurrentStore().ReadPendingResolutionOutbox();
            int count = pendingItems.Count;
            int index = count == 0 ? 0 : retry.NextIndex % count;
            for (int scanned = 0; scanned < count; scanned++)
            {
                NoteResolutionOutbox pending = pendingItems[index];
                index = index + 1 == count ? 0 : index + 1;
                if (pending.OwnerNetId != client.NetId || pending.SourceHostNetId != client.NetClient.HostNetId)
                    continue;
                retry.NextIndex = index;
                if (!Guid.TryParseExact(pending.SourceRun, "N", out Guid runId) || runId == Guid.Empty || pending.SourceRun != runId.ToString("N"))
                    throw new InvalidDataException("The pending note resolution has an invalid source run.");
                var message = new NoteOwnerResolution { Stage = pending.ProofPresent ? (byte)1 : (byte)2 };
                message.Source.RunId = runId;
                message.Source.TransactionId = pending.TransactionId;
                message.Source.OwnerId = pending.OwnerNetId;
                message.Source.RequestId = pending.TransactionId;
                message.Source.SourceBeforeSha256 = pending.SourceBeforeSha256;
                message.Source.SourceProfileId = pending.SourceProfileId;
                message.Source.SourcePath = pending.SourcePath;
                NoteProtocolHandshake.RequireUnchanged(markedCard: false, allowLocalCanonicalization: false);
                retry.Active = true;
                client.SendMessage(new CustomMessageWrapper { Message = message });
                return;
            }
            retry.Active = false;
        }
        catch (Exception ex)
        {
            retry.Active = true;
            MainFile.Logger.Error($"Could not send the durable note owner resolution: {ex}");
        }
    }

    internal static void AcceptOwnerResolution(NoteOwnerResolution message, ulong senderId, INetGameService service)
    {
        NoteRecoveryRequest source = message.Source;
        if (service is NetHostGameService host && !message.IsAcknowledgement)
        {
            if (!host.IsConnected || senderId != source.OwnerId || !NoteChoiceCodec.IsReadyPeer(host, senderId))
                throw new InvalidDataException("The note resolution sender is not the connected owner.");
            var expected = new NoteResolutionOutbox
            {
                TransactionId = source.TransactionId, SourceRun = source.RunId.ToString("N"), OwnerNetId = source.OwnerId,
                SourceHostNetId = host.NetId, SourceProfileId = source.SourceProfileId, SourcePath = source.SourcePath,
                SourceBeforeSha256 = source.SourceBeforeSha256, ProofPresent = message.Stage == 1
            };
            NoteRecovery.CurrentStore().MarkHostOwnerResolved(expected, host.NetId);
            message.IsAcknowledgement = true;
            try { host.SendMessage(new CustomMessageWrapper { Message = message }, senderId); }
            finally { NoteStartLobbyGuard.Reevaluate(host); }
            return;
        }
        if (service is not NetClientGameService client || !message.IsAcknowledgement || !client.IsConnected ||
            client.NetClient == null || !client.NetClient.IsConnected || senderId != client.NetClient.HostNetId || source.OwnerId != client.NetId)
            throw new InvalidDataException("The note resolution acknowledgement did not come from its host.");
        NoteSlotStore store = NoteRecovery.CurrentStore();
        string sourceRun = source.RunId.ToString("N");
        foreach (NoteResolutionOutbox pending in store.ReadPendingResolutionOutbox())
        {
            if (pending.TransactionId != source.TransactionId || pending.SourceRun != sourceRun ||
                pending.OwnerNetId != source.OwnerId || pending.SourceHostNetId != senderId ||
                pending.SourceProfileId != source.SourceProfileId || pending.SourcePath != source.SourcePath ||
                pending.SourceBeforeSha256 != source.SourceBeforeSha256 || pending.ProofPresent != (message.Stage == 1))
                continue;
            store.MarkResolutionDelivered(pending);
            RetryOwnerResolutions(client);
            return;
        }
    }

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.Update))]
    private static class RetryResolutionOnUpdate
    {
        private static void Postfix(NetClientGameService __instance)
        {
            if (ResolutionRetries.TryGetValue(__instance, out ResolutionRetry? retry) && retry.Active &&
                Environment.TickCount64 >= retry.NextAttempt)
                RetryOwnerResolutions(__instance);
        }
    }

    internal static void Initialize()
    {
        if (_initialized)
            return;
        NoteSavedSnapshot.Written += OnSnapshotWritten;
        _initialized = true;
    }

    internal static void Register(IRunState run, Guid transactionId, Player owner, NoteSlotStore? localStore)
    {
        Guid runId = NoteRunIdentity.RequireCurrent(run);
        if (transactionId == Guid.Empty || owner.RunState != run)
            throw new InvalidOperationException("The note transaction is not associated with its source run.");
        bool localOwner = RunManager.Instance.NetService.NetId == owner.NetId;
        if (localOwner != (localStore != null))
            throw new InvalidOperationException("Only the owning profile may provide the note slot.");
        if (!Watches.TryAdd(transactionId, new Watch
            {
                RunId = runId,
                TransactionId = transactionId,
                OwnerId = owner.NetId,
                LocalStore = localStore,
            }))
            throw new InvalidOperationException("The note transaction is already registered.");
    }

    internal static void MarkReady(IRunState run, Guid transactionId)
    {
        if (!Watches.TryGetValue(transactionId, out Watch? watch) ||
            watch.RunId != NoteRunIdentity.RequireCurrent(run) ||
            !NoteRunReceipt.Contains(run, transactionId))
            throw new InvalidOperationException("The note transaction has no matching run receipt.");
        watch.Ready = true;
        if (RunManager.Instance.NetService is NetHostGameService host && watch.LocalStore == null)
            TryResendSaved(host, watch.OwnerId);
        ApplyPendingConfirmation(watch);
    }

    internal static void RequestRecovery(IRunState run, Guid transactionId, Player owner, NoteSlotStore localStore)
    {
        var service = RunManager.Instance.NetService;
        if (service.Type != NetGameType.Client || !service.IsConnected || owner.RunState != run ||
            owner.NetId != service.NetId || transactionId == Guid.Empty)
            throw new InvalidOperationException("Only a connected note owner may request recovery.");
        Guid runId = NoteRunIdentity.RequireCurrent(run);
        NotePendingExchange? pending = localStore.ReadPending();
        if (pending == null || pending.TransactionId != transactionId || pending.SourceRun != runId.ToString("N") ||
            pending.OwnerNetId != owner.NetId || pending.SlotProfileId != SaveManager.Instance.CurrentProfileId ||
            pending.SourceIsLocal || !pending.SourceIsMultiplayer)
            throw new InvalidOperationException("The note recovery request does not match the pending remote source.");
        if (Watches.TryGetValue(transactionId, out Watch? watch))
        {
            if (watch.RunId != runId || watch.OwnerId != owner.NetId || !ReferenceEquals(watch.LocalStore, localStore))
                throw new InvalidOperationException("A different note recovery watch is already registered.");
            watch.Ready = true;
        }
        else
        {
            Watches.Add(transactionId, new Watch
            {
                RunId = runId, TransactionId = transactionId, OwnerId = owner.NetId,
                LocalStore = localStore, Ready = true
            });
        }
        Watches[transactionId].RecoveryEvidence = pending;
        Guid requestId = Guid.NewGuid();
        Watches[transactionId].RecoveryRequestId = requestId;
        NoteProtocolHandshake.RequireUnchanged(markedCard: false);
        service.SendMessage(new CustomMessageWrapper
        {
            Message = new NoteRecoveryRequest { RunId = runId, TransactionId = transactionId,
                OwnerId = owner.NetId, RequestId = requestId, SourceBeforeSha256 = pending.SourceBeforeSha256,
                SourceProfileId = pending.SourceProfileId, SourcePath = pending.SourcePath }
        });
    }

    internal static void RecheckRecovery(NoteRecoveryRequest request, ulong senderId)
    {
        if (RunManager.Instance.NetService is not NetHostGameService host || !host.IsConnected ||
            senderId != request.OwnerId || !NoteChoiceCodec.IsReadyPeer(host, senderId) ||
            request.RunId == Guid.Empty || request.TransactionId == Guid.Empty ||
            request.RequestId == Guid.Empty)
            throw new InvalidDataException("The note recovery request has an invalid owner or source.");
        try
        {
            var current = RunManager.Instance.State;
            if (current == null || NoteRunIdentity.RequireCurrent(current) != request.RunId)
                return;
            NoteSavedSnapshot.WithCurrentPrimary(multiplayer: true, snapshot =>
            {
                if (NoteRunReceipt.GetRunId(snapshot) != request.RunId)
                    return false;
                NoteHostSource? source = NoteRecovery.CurrentStore().ReadHostSource(
                    request.TransactionId, request.RunId.ToString("N"), request.OwnerId);
                if (source == null || source.SourceBeforeSha256 != request.SourceBeforeSha256 ||
                    source.SourceProfileId != request.SourceProfileId || source.SourcePath != request.SourcePath ||
                    !source.SourceIsMultiplayer)
                    return false;
                NoteCommitAcknowledgement? acknowledgement = null;
                if (NoteRecovery.HasVerifiedCommittedSource(current, request.TransactionId, request.RunId,
                        request.OwnerId, request.SourceBeforeSha256, request.SourceProfileId, request.SourcePath))
                    acknowledgement = NoteCommitAcknowledgement.For(request.RunId, request.TransactionId, request.OwnerId, request.RequestId);
                else if (source.AbortWrittenSha256 != null && source.ReloadOutputSha256 == source.AbortWrittenSha256 &&
                    NoteRecovery.HasVerifiedUnmodifiedReload(current, request.TransactionId, request.RunId,
                    request.OwnerId, request.SourceBeforeSha256, request.SourceProfileId, request.SourcePath))
                    acknowledgement = NoteCommitAcknowledgement.ForAbort(request.RunId, request.TransactionId, request.OwnerId, request.RequestId);
                if (acknowledgement == null)
                    return false;
                host.SendMessage(new CustomMessageWrapper { Message = acknowledgement }, request.OwnerId);
                return true;
            });
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"Could not recover note transaction {request.TransactionId:N}: {ex}");
        }
    }

    private static void OnSnapshotWritten(NotePrimaryEvidence evidence, bool multiplayer)
    {
        SerializableRun snapshot = evidence.Run;
        bool hasReadyWatch = false;
        foreach (Watch watch in Watches.Values)
            if (watch.Ready)
            {
                hasReadyWatch = true;
                break;
            }
        if (!hasReadyWatch)
            return;
        var service = RunManager.Instance.NetService
            ?? throw new InvalidOperationException("A ready note exchange cannot be confirmed before its network service is initialized.");
        if (service.Type is not (NetGameType.Host or NetGameType.Singleplayer))
            throw new InvalidOperationException("A ready note exchange cannot be confirmed by this network service.");
        Guid? runId = NoteRunReceipt.GetRunId(snapshot);
        if (!runId.HasValue)
            throw new InvalidOperationException("The written note source has no run identity.");
        var currentRun = RunManager.Instance.State;
        if (currentRun == null || NoteRunIdentity.RequireCurrent(currentRun) != runId.Value ||
            multiplayer != (service.Type == NetGameType.Host))
            throw new InvalidOperationException("The written note source does not match the active run.");
        foreach (Watch watch in new List<Watch>(Watches.Values))
        {
            if (!watch.Ready || watch.RunId != runId)
                continue;
            NoteHostSource? durable = NoteRecovery.CurrentStore().ReadHostSource(
                watch.TransactionId, watch.RunId.ToString("N"), watch.OwnerId);
            if (durable == null || durable.SourceProfileId != evidence.ProfileId ||
                durable.SourcePath != evidence.RelativePath || durable.SourceIsMultiplayer != multiplayer ||
                durable.CommitReceipt == null || durable.CommitReceipt != NoteRunReceipt.SavedToken(snapshot, watch.TransactionId) ||
                durable.CommitReceipt != NoteRunReceipt.StateToken(currentRun, watch.TransactionId) ||
                durable.CommitWrittenSha256 == null || !NoteRecovery.HasCommittedWritten(watch.TransactionId, evidence, multiplayer))
                throw new InvalidOperationException("The written note source has no matching durable commit proof.");
            if (watch.LocalStore != null)
            {
                NotePendingExchange? pending = watch.LocalStore.ReadPending();
                if (pending == null || pending.TransactionId != watch.TransactionId || pending.OwnerNetId != watch.OwnerId ||
                    pending.SourceRun != watch.RunId.ToString("N") || pending.SourceBeforeSha256 != durable.SourceBeforeSha256 ||
                    pending.SourceProfileId != durable.SourceProfileId || pending.SourcePath != durable.SourcePath ||
                    pending.SourceIsMultiplayer != durable.SourceIsMultiplayer)
                    throw new InvalidOperationException("The local note reservation does not match its durable source proof.");
            }
            try
            {
                if (watch.LocalStore != null)
                {
                    CommitLocal(watch, proofPresent: true);
                }
                else if (service.Type == NetGameType.Host && service.IsConnected)
                {
                    service.SendMessage(new CustomMessageWrapper
                    {
                        Message = NoteCommitAcknowledgement.For(watch.RunId, watch.TransactionId, watch.OwnerId)
                    }, watch.OwnerId);
                }
            }
            catch (Exception ex)
            {
                MainFile.Logger.Error($"Could not confirm note transaction {watch.TransactionId:N}: {ex}");
                throw new InvalidOperationException("The saved note exchange could not be confirmed.", ex);
            }
            if (service is NetHostGameService host && host.IsConnected && RunManager.Instance.State is { } current)
            {
                foreach (NetClientData peer in host.ConnectedPeers)
                {
                    if (!peer.readyForBroadcasting || peer.peerId == watch.OwnerId || current.GetPlayer(peer.peerId) == null)
                        continue;
                    try
                    {
                        host.SendMessage(new CustomMessageWrapper { Message = new NoteCommitNotice {
                            RunId = watch.RunId, TransactionId = watch.TransactionId, OwnerId = watch.OwnerId
                        } }, peer.peerId);
                    }
                    catch (Exception ex)
                    {
                        MainFile.Logger.Error($"Could not notify note participant {peer.peerId}: {ex}");
                    }
                }
            }
        }
    }

    private static void TryResendSaved(NetHostGameService host, ulong ownerId)
    {
        if (!host.IsConnected || !ReferenceEquals(RunManager.Instance.NetService, host))
            return;
        bool pending = false;
        foreach (Watch watch in Watches.Values)
            if (watch.Ready && watch.LocalStore == null && watch.OwnerId == ownerId)
            {
                pending = true;
                break;
            }
        if (!pending)
            return;
        try
        {
            NoteSavedSnapshot.WithCurrentPrimaryEvidence(multiplayer: true, evidence =>
            {
                Guid? runId = NoteRunReceipt.GetRunId(evidence.Run);
                var current = RunManager.Instance.State;
                if (!runId.HasValue || current == null || NoteRunIdentity.RequireCurrent(current) != runId.Value)
                    return false;
                foreach (Watch watch in new List<Watch>(Watches.Values))
                {
                    if (!watch.Ready || watch.LocalStore != null || watch.OwnerId != ownerId || watch.RunId != runId)
                        continue;
                    NoteHostSource? durable = NoteRecovery.CurrentStore().ReadHostSource(
                        watch.TransactionId, watch.RunId.ToString("N"), watch.OwnerId);
                    if (durable?.CommitReceipt == null)
                        continue;
                    if (durable.SourceProfileId != evidence.ProfileId || durable.SourcePath != evidence.RelativePath ||
                        !durable.SourceIsMultiplayer || durable.CommitReceipt != NoteRunReceipt.StateToken(current, watch.TransactionId) ||
                        !NoteRecovery.HasCommittedWritten(watch.TransactionId, evidence, multiplayer: true))
                        throw new InvalidOperationException("The saved note source no longer matches its durable commit proof.");
                    host.SendMessage(new CustomMessageWrapper
                    {
                        Message = NoteCommitAcknowledgement.For(watch.RunId, watch.TransactionId, watch.OwnerId)
                    }, ownerId);
                }
                return true;
            });
        }
        catch (Exception ex)
        {
            // A missing, replaced, actively written or unreadable primary leaves the slot pending.
            MainFile.Logger.Error($"Could not recheck the saved note source for {ownerId}: {ex}");
        }
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.SetPeerReadyForBroadcasting))]
    private static class RetryOnReconnect
    {
        private static void Postfix(NetHostGameService __instance, ulong peerId) => TryResendSaved(__instance, peerId);
    }

    internal static void Accept(NoteCommitAcknowledgement message, ulong senderId)
    {
        var service = RunManager.Instance.NetService;
        IRunState? currentRun = RunManager.Instance.State;
        if (service.Type != NetGameType.Client || !service.IsConnected || service is not INetClientGameService client ||
            client.NetClient == null || !client.NetClient.IsConnected || senderId != client.NetClient.HostNetId ||
            currentRun == null || NoteRunIdentity.RequireCurrent(currentRun) != message.RunId ||
            message.OwnerId != service.NetId || (!message.IsWritten && !message.IsAborted) ||
            !Watches.TryGetValue(message.TransactionId, out Watch? watch) ||
            watch.LocalStore == null || watch.RunId != message.RunId ||
            watch.OwnerId != message.OwnerId ||
            (watch.RecoveryEvidence == null ? message.RecoveryRequestId != Guid.Empty :
                message.RecoveryRequestId == Guid.Empty || message.RecoveryRequestId != watch.RecoveryRequestId) ||
            (message.IsAborted && watch.RecoveryEvidence == null))
            throw new InvalidDataException("The note acknowledgement does not match a ready local exchange.");
        if (watch.PendingAcknowledgement != null)
            throw new InvalidDataException("The note acknowledgement was already received.");
        watch.PendingAcknowledgement = message;
        ApplyPendingConfirmation(watch);
    }

    internal static void AcceptNotice(NoteCommitNotice message, ulong senderId)
    {
        var service = RunManager.Instance.NetService;
        IRunState? current = RunManager.Instance.State;
        if (service.Type != NetGameType.Client || !service.IsConnected || service is not INetClientGameService client ||
            client.NetClient == null || !client.NetClient.IsConnected || senderId != client.NetClient.HostNetId ||
            current == null || NoteRunIdentity.RequireCurrent(current) != message.RunId ||
            message.OwnerId == service.NetId || current.GetPlayer(message.OwnerId) == null ||
            !Watches.TryGetValue(message.TransactionId, out Watch? watch) ||
            watch.LocalStore != null || watch.RunId != message.RunId || watch.OwnerId != message.OwnerId)
            throw new InvalidDataException("The note completion notice does not match a participant.");
        if (watch.PendingNotice)
            throw new InvalidDataException("The note completion notice was already received.");
        watch.PendingNotice = true;
        ApplyPendingConfirmation(watch);
    }

    private static void ApplyPendingConfirmation(Watch watch)
    {
        if ((!watch.PendingNotice && watch.PendingAcknowledgement == null) || !watch.Ready ||
            (watch.RecoveryEvidence == null && !NoteSaveBarrier.IsReady(watch.TransactionId)))
            return;
        var service = RunManager.Instance.NetService;
        IRunState? currentRun = RunManager.Instance.State;
        if (service is not INetClientGameService client || service.Type != NetGameType.Client || !service.IsConnected ||
            client.NetClient == null || !client.NetClient.IsConnected || currentRun == null ||
            NoteRunIdentity.RequireCurrent(currentRun) != watch.RunId || currentRun.GetPlayer(watch.OwnerId) == null ||
            !Watches.TryGetValue(watch.TransactionId, out Watch? currentWatch) || !ReferenceEquals(currentWatch, watch))
            throw new InvalidOperationException("The note confirmation no longer belongs to the connected run.");
        if (watch.RecoveryEvidence == null)
            NoteSaveBarrier.RequireConnected(watch.TransactionId);
        if (watch.PendingAcknowledgement is { } acknowledgement)
        {
            if (service.NetId != watch.OwnerId || acknowledgement.RunId != watch.RunId ||
                acknowledgement.TransactionId != watch.TransactionId || acknowledgement.OwnerId != watch.OwnerId ||
                (!acknowledgement.IsWritten && !acknowledgement.IsAborted) ||
                (watch.RecoveryEvidence == null ? acknowledgement.RecoveryRequestId != Guid.Empty :
                    acknowledgement.RecoveryRequestId == Guid.Empty || acknowledgement.RecoveryRequestId != watch.RecoveryRequestId) ||
                (acknowledgement.IsAborted && watch.RecoveryEvidence == null))
                throw new InvalidDataException("The pending note acknowledgement no longer matches its transaction.");
            CommitLocal(watch, proofPresent: acknowledgement.IsWritten);
        }
        else if (watch.PendingNotice)
        {
            NoteSaveBarrier.ConfirmResolved(watch.TransactionId);
            Watches.Remove(watch.TransactionId);
        }
    }

    [HarmonyPatch(typeof(NoteSaveBarrier), nameof(NoteSaveBarrier.MarkReady))]
    private static class ApplyConfirmationWhenReady
    {
        private static void Postfix(Guid transactionId)
        {
            if (Watches.TryGetValue(transactionId, out Watch? watch))
                ApplyPendingConfirmation(watch);
        }
    }

    private static void CommitLocal(Watch watch, bool proofPresent)
    {
        NoteSlotStore store = watch.LocalStore ?? throw new InvalidOperationException("The note slot is not local.");
        NotePendingExchange? pending = store.ReadPending();
        string source = watch.RunId.ToString("N");
        if (pending == null || pending.TransactionId != watch.TransactionId || pending.OwnerNetId != watch.OwnerId ||
            pending.SlotProfileId != SaveManager.Instance.CurrentProfileId || pending.SourceRun != source ||
            (proofPresent && pending.OutgoingCardJson == null) || (!proofPresent && watch.RecoveryEvidence == null))
            throw new InvalidOperationException("The note reservation no longer matches the saved transaction.");
        if (watch.RecoveryEvidence is { } evidence &&
            (pending.SourceBeforeSha256 != evidence.SourceBeforeSha256 || pending.SourceProfileId != evidence.SourceProfileId ||
             pending.SourcePath != evidence.SourcePath || pending.SlotProfileId != evidence.SlotProfileId ||
             pending.SourceIsLocal != evidence.SourceIsLocal || pending.SourceIsMultiplayer != evidence.SourceIsMultiplayer ||
             pending.OutgoingCardJson != evidence.OutgoingCardJson || pending.PreviousCardJson != evidence.PreviousCardJson))
            throw new InvalidOperationException("The note recovery reservation changed while awaiting confirmation.");
        store.ResolveFromSavedSource(watch.TransactionId, source, proofPresent);
        NoteSaveBarrier.ConfirmResolved(watch.TransactionId);
        Watches.Remove(watch.TransactionId);
        RetryOwnerResolutions();
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.CleanUp))]
    private static class ClearRun
    {
        private static void Postfix(RunManager __instance)
        {
            if (__instance.State == null)
                Watches.Clear();
        }
    }
}

/// <summary>Defers native start until the current profile's prior note source has been resolved.</summary>
internal static class NoteStartLobbyGuard
{
    private sealed class Lifetime
    {
        internal SaveManager? Manager;
        internal int ProfileId = -1;
        internal long ProfileEpoch;
        internal volatile bool Closed;
        internal volatile bool Blocked;
    }

    private sealed class PendingStart
    {
        internal readonly WeakReference<StartRunLobby> Lobby;
        internal PendingStart(StartRunLobby lobby) => Lobby = new WeakReference<StartRunLobby>(lobby);
    }

    private sealed class EmbarkAttempt
    {
        internal required StartRunLobby Lobby;
        internal required Lifetime Life;
        internal EmbarkAttempt? Previous;
        internal bool WasReady;
        internal bool WasEnabled;
        internal required NConfirmButton EmbarkButton;
        internal required NBackButton BackButton;
        internal bool BackWasEnabled;
        internal NCharacterSelectButton[] DisabledCharacters = Array.Empty<NCharacterSelectButton>();
        internal bool GateSeen;
        internal bool GateRejected;
        internal WeakReference<NAcceptTutorialsFtue>? Tutorial;
    }

    private sealed class TutorialCompletion
    {
        internal required NAcceptTutorialsFtue Tutorial;
        internal required WeakReference<NCharacterSelectScreen> Screen;
        internal required EmbarkAttempt Attempt;
        internal TutorialCompletion? Previous;
        internal bool Explain;
    }

    private static readonly object Gate = new();
    private static readonly ConditionalWeakTable<StartRunLobby, Lifetime> Lifetimes = new();
    private static readonly ConditionalWeakTable<INetGameService, PendingStart> CurrentLobbies = new();
    private static readonly ConditionalWeakTable<INetGameService, PendingStart> PendingStarts = new();
    private static readonly ConditionalWeakTable<NCharacterSelectScreen, EmbarkAttempt> DeferredEmbarks = new();
    private static readonly MethodInfo NativeStart = AccessTools.Method(typeof(StartRunLobby), "BeginRunForAllPlayersIfAllReady")
        ?? throw new MissingMethodException(typeof(StartRunLobby).FullName, "BeginRunForAllPlayersIfAllReady");
    private static readonly FieldInfo BeginningRun = AccessTools.Field(typeof(StartRunLobby), "_isBeginningRun")
        ?? throw new MissingFieldException(typeof(StartRunLobby).FullName, "_isBeginningRun");
    private static readonly MethodInfo NativeUnready = AccessTools.Method(typeof(NCharacterSelectScreen), "OnUnreadyPressed")
        ?? throw new MissingMethodException(typeof(NCharacterSelectScreen).FullName, "OnUnreadyPressed");
    private static readonly object?[] UnreadyArguments = [null];
    private static long _profileEpoch;
    [ThreadStatic] private static StartRunLobby? _attemptLobby;
    [ThreadStatic] private static EmbarkAttempt? _embarkAttempt;
    [ThreadStatic] private static TutorialCompletion? _tutorialCompletion;
    private readonly record struct StartAttemptState(bool Entered, StartRunLobby? Previous);

    private static Lifetime CaptureLifetime()
    {
        var life = new Lifetime();
        try
        {
            long epoch = Volatile.Read(ref _profileEpoch);
            SaveManager manager = SaveManager.Instance;
            int profile = manager.CurrentProfileId;
            if (epoch != Volatile.Read(ref _profileEpoch) || !ReferenceEquals(manager, SaveManager.Instance))
                throw new InvalidOperationException("The save profile changed while the lobby was created.");
            life.Manager = manager;
            life.ProfileId = profile;
            life.ProfileEpoch = epoch;
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"Could not bind the start lobby to its save profile: {ex}");
        }
        return life;
    }

    private static void Register(StartRunLobby lobby)
    {
        Lifetimes.GetValue(lobby, static _ => CaptureLifetime());
        lock (Gate)
        {
            if (CurrentLobbies.TryGetValue(lobby.NetService, out PendingStart? previous) &&
                previous.Lobby.TryGetTarget(out StartRunLobby? old))
            {
                if (ReferenceEquals(old, lobby))
                    return;
                if (Lifetimes.TryGetValue(old, out Lifetime? oldLife))
                    oldLife.Closed = true;
            }
            CurrentLobbies.Remove(lobby.NetService);
            PendingStarts.Remove(lobby.NetService);
            CurrentLobbies.Add(lobby.NetService, new PendingStart(lobby));
        }
    }

    private static void Close(StartRunLobby lobby)
    {
        if (Lifetimes.TryGetValue(lobby, out Lifetime? life))
            life.Closed = true;
        lock (Gate)
            if (CurrentLobbies.TryGetValue(lobby.NetService, out PendingStart? active) &&
                active.Lobby.TryGetTarget(out StartRunLobby? current) && ReferenceEquals(current, lobby))
                CurrentLobbies.Remove(lobby.NetService);
        Forget(lobby);
    }

    private static bool IsCurrent(StartRunLobby lobby, Lifetime life)
    {
        lock (Gate)
            if (!CurrentLobbies.TryGetValue(lobby.NetService, out PendingStart? active) ||
                !active.Lobby.TryGetTarget(out StartRunLobby? current) || !ReferenceEquals(current, lobby))
                return false;
        if (life.Closed || life.Manager == null || life.ProfileId < 0 || life.ProfileEpoch != Volatile.Read(ref _profileEpoch) ||
            !ReferenceEquals(life.Manager, SaveManager.Instance) || life.Manager.CurrentProfileId != life.ProfileId)
            return false;
        return lobby.NetService.Type != NetGameType.Host || lobby.NetService.IsConnected;
    }
    private static bool CanEmbarkSingleplayer(StartRunLobby lobby)
    {
        if (!Lifetimes.TryGetValue(lobby, out Lifetime? life))
            return false;
        bool allowed = IsCurrent(lobby, life) && NoteRecovery.CanStartNewRun(multiplayer: false) && IsCurrent(lobby, life);
        life.Blocked = !allowed;
        return allowed;
    }

    private static bool CanRestoreEmbark(NCharacterSelectScreen screen, EmbarkAttempt attempt) =>
        !attempt.WasReady && screen.IsValid() && screen.IsInsideTree() && screen.IsVisibleInTree() &&
        ReferenceEquals(screen.Lobby, attempt.Lobby) && attempt.Lobby.NetService.Type == NetGameType.Singleplayer &&
        BeginningRun.GetValue(attempt.Lobby) is false && attempt.EmbarkButton.IsValid() &&
        attempt.BackButton.IsValid() && screen.IsAncestorOf(attempt.EmbarkButton) && screen.IsAncestorOf(attempt.BackButton);

    private static bool RestoreBlockedEmbark(NCharacterSelectScreen screen, EmbarkAttempt attempt)
    {
        if (!CanRestoreEmbark(screen, attempt))
            return false;
        if (IsCurrent(attempt.Lobby, attempt.Life))
            NativeUnready.Invoke(screen, UnreadyArguments);
        if (!CanRestoreEmbark(screen, attempt))
            return false;
        if (!IsCurrent(attempt.Lobby, attempt.Life))
        {
            // Do not mutate an obsolete lobby or start against the new profile. Leave an exit.
            Close(attempt.Lobby);
            attempt.EmbarkButton.Disable();
            attempt.BackButton.Enable();
            return true;
        }
        // Native unready enables every character. Preserve the controls disabled before this attempt.
        foreach (NCharacterSelectButton button in attempt.DisabledCharacters)
            if (button.IsValid() && screen.IsAncestorOf(button))
                button.Disable();
        if (!attempt.WasEnabled)
            attempt.EmbarkButton.Disable();
        if (!attempt.BackWasEnabled)
            attempt.BackButton.Disable();
        return true;
    }

    private static void ExplainBlockedEmbark(NCharacterSelectScreen? screen = null)
    {
        if (screen != null && _tutorialCompletion is { } completion &&
            completion.Screen.TryGetTarget(out NCharacterSelectScreen? expected) && ReferenceEquals(expected, screen) &&
            ReferenceEquals(NModalContainer.Instance?.OpenModal, completion.Tutorial))
        {
            completion.Explain = true;
            return;
        }
        try
        {
            bool contextChanged = screen != null &&
                (!Lifetimes.TryGetValue(screen.Lobby, out Lifetime? life) || !IsCurrent(screen.Lobby, life));
            string key = contextChanged ? "SPIRE1-NOTE_FOR_YOURSELF.startContextChanged" : "SPIRE1-NOTE_FOR_YOURSELF.newRunBlocked";
            MainFile.Logger.Warn(contextChanged ? "The character selection context changed; return before starting a run." :
                "The run cannot start until this profile's note sources are available and resolved.");
            NModalContainer? container = NModalContainer.Instance;
            if (container == null)
            {
                MainFile.Logger.Warn("The note source explanation has no active modal container.");
                return;
            }
            var title = new LocString("events", key + ".title");
            var body = new LocString("events", key + ".body");
            NErrorPopup? popup = NErrorPopup.Create(title, body, cancel: null, showReportBugButton: false);
            if (popup != null)
                container.Add(popup);
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"Could not show the note source explanation: {ex}");
        }
    }

    private static void RecordEmbarkGate(StartRunLobby lobby, bool rejected)
    {
        if (_embarkAttempt is not { } attempt || !ReferenceEquals(attempt.Lobby, lobby))
            return;
        attempt.GateSeen = true;
        attempt.GateRejected |= rejected;
    }

    [HarmonyPatch(typeof(NAcceptTutorialsFtue), nameof(NAcceptTutorialsFtue.Create))]
    private static class CaptureTutorialModal
    {
        private static void Postfix(NCharacterSelectScreen charSelectScreen, NAcceptTutorialsFtue? __result, bool __runOriginal)
        {
            if (__runOriginal && __result != null && _embarkAttempt is { } attempt && ReferenceEquals(charSelectScreen.Lobby, attempt.Lobby))
                attempt.Tutorial = new WeakReference<NAcceptTutorialsFtue>(__result);
        }
    }

    [HarmonyPatch]
    private static class ExplainAfterTutorialCloses
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(NAcceptTutorialsFtue), "NoTutorials")
                ?? throw new MissingMethodException(typeof(NAcceptTutorialsFtue).FullName, "NoTutorials");
            yield return AccessTools.Method(typeof(NAcceptTutorialsFtue), "YesTutorials")
                ?? throw new MissingMethodException(typeof(NAcceptTutorialsFtue).FullName, "YesTutorials");
        }

        private static void Prefix(NAcceptTutorialsFtue __instance, NCharacterSelectScreen ____charSelectScreen,
            out TutorialCompletion? __state)
        {
            __state = null;
            if (!DeferredEmbarks.TryGetValue(____charSelectScreen, out EmbarkAttempt? attempt) ||
                attempt.Tutorial == null || !attempt.Tutorial.TryGetTarget(out NAcceptTutorialsFtue? tutorial) ||
                !ReferenceEquals(tutorial, __instance) || !ReferenceEquals(NModalContainer.Instance?.OpenModal, __instance))
                return;
            __state = new TutorialCompletion { Tutorial = __instance, Screen = new(____charSelectScreen),
                Attempt = attempt, Previous = _tutorialCompletion };
            _tutorialCompletion = __state;
        }

        private static void Postfix(TutorialCompletion? __state, bool __runOriginal)
        {
            if (!__runOriginal || __state is not { Explain: true } || !__state.Screen.TryGetTarget(out NCharacterSelectScreen? screen) ||
                NModalContainer.Instance?.OpenModal != null || !CanRestoreEmbark(screen, __state.Attempt))
                return;
            ExplainBlockedEmbark(screen);
        }

        private static Exception? Finalizer(Exception? __exception, TutorialCompletion? __state)
        {
            if (__state != null && ReferenceEquals(_tutorialCompletion, __state))
                _tutorialCompletion = __state.Previous;
            return __exception;
        }
    }

    [HarmonyPatch(typeof(NCharacterSelectScreen), "OnEmbarkPressed")]
    private static class GuardSingleplayerEmbark
    {
        private static bool Prefix(NCharacterSelectScreen __instance, StartRunLobby ____lobby, NConfirmButton ____embarkButton,
            NBackButton ____backButton, Godot.Control ____charButtonContainer, out EmbarkAttempt? __state)
        {
            __state = null;
            if (____lobby == null)
                return false;
            if (____lobby.NetService.Type != NetGameType.Singleplayer)
                return true;
            try
            {
                if (CanEmbarkSingleplayer(____lobby) && Lifetimes.TryGetValue(____lobby, out Lifetime? life))
                {
                    bool deferred = DeferredEmbarks.TryGetValue(__instance, out EmbarkAttempt? previous) &&
                        ReferenceEquals(previous.Lobby, ____lobby) && ReferenceEquals(previous.Life, life);
                    __state = new EmbarkAttempt { Lobby = ____lobby, Life = life, Previous = _embarkAttempt,
                        EmbarkButton = ____embarkButton, BackButton = ____backButton,
                        WasReady = deferred ? previous!.WasReady : ____lobby.LocalPlayer.isReady,
                        WasEnabled = deferred ? previous!.WasEnabled : ____embarkButton.IsEnabled,
                        BackWasEnabled = deferred ? previous!.BackWasEnabled : ____backButton.IsEnabled,
                        DisabledCharacters = deferred ? previous!.DisabledCharacters :
                            ____charButtonContainer.GetChildren().OfType<NCharacterSelectButton>().Where(button => !button.IsEnabled).ToArray() };
                    _embarkAttempt = __state;
                    return true;
                }
                if (DeferredEmbarks.TryGetValue(__instance, out EmbarkAttempt? pending) &&
                    ReferenceEquals(pending.Lobby, ____lobby) && CanRestoreEmbark(__instance, pending))
                {
                    DeferredEmbarks.Remove(__instance);
                    RestoreBlockedEmbark(__instance, pending);
                }
            }
            catch (Exception ex)
            {
                MainFile.Logger.Error($"Could not check or restore the note source before embarking: {ex}");
            }
            ExplainBlockedEmbark(__instance);
            return false;
        }

        private static void Postfix(NCharacterSelectScreen __instance, NConfirmButton ____embarkButton, EmbarkAttempt? __state,
            bool __runOriginal)
        {
            if (__state == null || !__runOriginal)
                return;
            try
            {
                if (!__state.GateSeen)
                {
                    if (__state.WasEnabled && !____embarkButton.IsEnabled && CanRestoreEmbark(__instance, __state) &&
                        __state.Tutorial != null && __state.Tutorial.TryGetTarget(out NAcceptTutorialsFtue? tutorial) &&
                        ReferenceEquals(NModalContainer.Instance?.OpenModal, tutorial))
                    {
                        DeferredEmbarks.Remove(__instance);
                        DeferredEmbarks.Add(__instance, __state);
                    }
                    return;
                }
                DeferredEmbarks.Remove(__instance);
                if (__state.GateRejected && RestoreBlockedEmbark(__instance, __state))
                    ExplainBlockedEmbark(__instance);
            }
            catch (Exception ex)
            {
                MainFile.Logger.Error($"Could not restore the blocked singleplayer lobby: {ex}");
            }
        }

        private static Exception? Finalizer(Exception? __exception, EmbarkAttempt? __state)
        {
            if (__state != null && ReferenceEquals(_embarkAttempt, __state))
                _embarkAttempt = __state.Previous;
            return __exception;
        }
    }

    private static void Forget(StartRunLobby lobby)
    {
        lock (Gate)
            if (PendingStarts.TryGetValue(lobby.NetService, out PendingStart? pending) &&
                pending.Lobby.TryGetTarget(out StartRunLobby? current) && ReferenceEquals(current, lobby))
                PendingStarts.Remove(lobby.NetService);
    }

    private static void Remember(StartRunLobby lobby)
    {
        lock (Gate)
        {
            PendingStarts.Remove(lobby.NetService);
            PendingStarts.Add(lobby.NetService, new PendingStart(lobby));
        }
    }

    internal static void Reevaluate(NetHostGameService host)
    {
        StartRunLobby? lobby;
        lock (Gate)
        {
            if (!PendingStarts.TryGetValue(host, out PendingStart? pending))
                return;
            if (!pending.Lobby.TryGetTarget(out lobby))
            {
                PendingStarts.Remove(host);
                return;
            }
            PendingStarts.Remove(host);
        }
        try
        {
            if (!ReferenceEquals(lobby.NetService, host) || !host.IsConnected ||
                !Lifetimes.TryGetValue(lobby, out Lifetime? life) || !IsCurrent(lobby, life) ||
                BeginningRun.GetValue(lobby) is not false)
                return;
            NativeStart.Invoke(lobby, null);
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"Could not recheck the note source before starting the run: {ex}");
        }
    }

    [HarmonyPatch]
    private static class RememberLobbyLifetime
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (ConstructorInfo constructor in typeof(StartRunLobby).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                yield return constructor;
        }

        private static void Postfix(StartRunLobby __instance) => Register(__instance);
    }

    [HarmonyPatch(typeof(StartRunLobby), nameof(StartRunLobby.CleanUp))]
    private static class ForgetClosedLobby
    {
        private static void Prefix(StartRunLobby __instance) => Close(__instance);
    }

    [HarmonyPatch(typeof(StartRunLobby), "OnDisconnected")]
    private static class ForgetDisconnectedLobby
    {
        private static void Prefix(StartRunLobby __instance) => Close(__instance);
    }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SwitchProfileId))]
    private static class InvalidateSwitchedProfile
    {
        private static void Prefix() => Interlocked.Increment(ref _profileEpoch);
    }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.InitProfileId))]
    private static class InvalidateInitializedProfile
    {
        private static void Prefix() => Interlocked.Increment(ref _profileEpoch);
    }

    [HarmonyPatch(typeof(StartRunLobby), "BeginRunForAllPlayersIfAllReady")]
    private static class MarkNativeStartAttempt
    {
        private static void Prefix(StartRunLobby __instance, out StartAttemptState __state)
        {
            __state = new StartAttemptState(true, _attemptLobby);
            _attemptLobby = __instance;
        }
        private static Exception? Finalizer(Exception? __exception, StartAttemptState __state)
        {
            if (__state.Entered)
                _attemptLobby = __state.Previous;
            return __exception;
        }
    }

    [HarmonyPatch(typeof(StartRunLobby), nameof(StartRunLobby.IsAboutToBeginGame))]
    private static class GuardNativeAdmission
    {
        private static void Postfix(StartRunLobby __instance, bool ____isBeginningRun, ref bool __result)
        {
            if (__instance.NetService.Type is not (NetGameType.Host or NetGameType.Singleplayer))
                return;
            if (!Lifetimes.TryGetValue(__instance, out Lifetime? life))
            {
                if (ReferenceEquals(_attemptLobby, __instance))
                    RecordEmbarkGate(__instance, rejected: true);
                __result = false;
                return;
            }
            if (!ReferenceEquals(_attemptLobby, __instance))
            {
                try { if (life.Blocked || !IsCurrent(__instance, life)) __result = false; }
                catch { __result = false; }
                return;
            }
            RecordEmbarkGate(__instance, rejected: false);
            if (!__result)
            {
                life.Blocked = false;
                Forget(__instance);
                return;
            }
            try
            {
                if (!IsCurrent(__instance, life) || ____isBeginningRun)
                {
                    life.Blocked = true;
                    RecordEmbarkGate(__instance, rejected: true);
                    __result = false;
                    Forget(__instance);
                    MainFile.Logger.Warn("The run cannot start because its lobby or save profile changed.");
                    return;
                }
                bool allowed = NoteRecovery.CanStartNewRun(__instance.NetService.Type == NetGameType.Host);
                if (allowed && IsCurrent(__instance, life))
                {
                    life.Blocked = false;
                    Forget(__instance);
                    return;
                }
                __result = false;
                life.Blocked = true;
                RecordEmbarkGate(__instance, rejected: true);
                if (__instance.NetService.Type == NetGameType.Host && IsCurrent(__instance, life))
                    Remember(__instance);
                else
                    Forget(__instance);
                MainFile.Logger.Warn("The run is waiting for this profile's note sources to be available and resolved.");
            }
            catch (Exception ex)
            {
                __result = false;
                life.Blocked = true;
                RecordEmbarkGate(__instance, rejected: true);
                Forget(__instance);
                MainFile.Logger.Error($"Could not check the note source before starting the run: {ex}");
            }
        }
    }
}

/// <summary>Checks physical origin before Note message dispatch.</summary>
internal static class NoteAcknowledgementTransport
{
    private enum Envelope { Other, InvalidWrapper, Acknowledgement, Notice, Choice, Option, Recovery, OwnerResolution, ResolutionAcknowledgement }
    private const int AcknowledgementBytes = 1 + 8 + 4 + 16 + 16 + 8 + 1 + 16;
    private const int NoticeBytes = 1 + 8 + 4 + 16 + 16 + 8;
    private const int MinimumChoiceBytes = 1 + 8 + 4 + 16 + 8 + 17 * 4 + 1;
    private const int MinimumOptionBytes = 1 + 8 + 4 + 16 + 8 + 4 + 4 + 1;
    private const int MinimumRecoveryBytes = 1 + 8 + 4 + 16 + 16 + 8 + 16 + 32 + 4 + 4;
    private const int MinimumResolutionBytes = MinimumRecoveryBytes + 2;
    private const int MaxBufferedNoteMessages = 128;
    private const int MaxBufferedNoteBytes = 8 * 1024 * 1024;
    private static readonly CustomMessageWrapper ResolutionType = new() { Message = new NoteOwnerResolution() };
    private static readonly FieldInfo BufferingField = typeof(NetMessageBus).GetField("_isBufferingMessages", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("The native message buffering state is unavailable.");
    private static readonly FieldInfo BufferedMessagesField = typeof(NetMessageBus).GetField("_bufferedMessages", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("The native message buffer is unavailable.");

    private static bool CanBufferNote(NetMessageBus bus, int incomingBytes)
    {
        if (BufferingField.GetValue(bus) is not true)
            return true;
        var messages = BufferedMessagesField.GetValue(bus) as List<(INetMessage, ulong)>
            ?? throw new InvalidOperationException("The native message buffer has an unexpected type.");
        int count = 0;
        long bytes = incomingBytes;
        foreach (var (message, _) in messages)
        {
            if (message is not CustomMessageWrapper wrapper)
                continue;
            if (wrapper.Message is NoteChoiceMessage choice)
                bytes += (long)choice.PayloadBytes + 128;
            else if (wrapper.Message is NoteRecoveryRequest recovery)
                bytes += Encoding.UTF8.GetByteCount(recovery.SourcePath) + 128L;
            else if (wrapper.Message is NoteOwnerResolution resolution)
                bytes += Encoding.UTF8.GetByteCount(resolution.Source.SourcePath) + 128L;
            else if (wrapper.Message is NoteOptionMessage or NoteCommitAcknowledgement or NoteCommitNotice)
                bytes += 128;
            else
                continue;
            count++;
        }
        return count < MaxBufferedNoteMessages && bytes <= MaxBufferedNoteBytes;
    }

    private static void ClearBufferedNotes(NetMessageBus bus, ulong? sender)
    {
        // SetBufferMessages(false) enumerates the same list, so never mutate during release.
        if (BufferingField.GetValue(bus) is not true)
            return;
        var messages = BufferedMessagesField.GetValue(bus) as List<(INetMessage, ulong)>
            ?? throw new InvalidOperationException("The native message buffer has an unexpected type.");
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            var (message, owner) = messages[i];
            if ((!sender.HasValue || sender.Value == owner) && message is CustomMessageWrapper wrapper &&
                wrapper.Message is NoteChoiceMessage or NoteOptionMessage or NoteRecoveryRequest or NoteCommitAcknowledgement or NoteCommitNotice or NoteOwnerResolution)
                messages.RemoveAt(i);
        }
    }

    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.OnPeerDisconnected))]
    private static class HostDisconnected
    {
        private static void Postfix(ulong peerId, NetMessageBus ____messageBus) => ClearBufferedNotes(____messageBus, peerId);
    }

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.OnDisconnectedFromHost))]
    private static class ClientDisconnected
    {
        private static void Postfix(NetMessageBus ____messageBus) => ClearBufferedNotes(____messageBus, null);
    }

    private static Envelope Classify(byte[] packet, out ulong declaredSender, out ulong choiceOwner)
    {
        declaredSender = 0;
        choiceOwner = 0;
        byte wrapperId = CustomMessageWrapper.WrapperMessageId;
        if (wrapperId == 0 || packet.Length == 0 || packet[0] != wrapperId)
            return Envelope.Other;
        if (packet.Length < 13)
            return Envelope.InvalidWrapper;
        var reader = new PacketReader();
        reader.Reset(packet);
        reader.ReadByte();
        declaredSender = reader.ReadULong();
        int messageType = reader.ReadInt();
        int acknowledgementType;
        int noticeType;
        int choiceType;
        int recoveryType;
        int optionType;
        int resolutionType;
        try
        {
            acknowledgementType = new CustomMessageWrapper { Message = new NoteCommitAcknowledgement() }.MessageType;
            noticeType = new CustomMessageWrapper { Message = new NoteCommitNotice() }.MessageType;
            choiceType = new CustomMessageWrapper { Message = new NoteChoiceMessage() }.MessageType;
            recoveryType = new CustomMessageWrapper { Message = new NoteRecoveryRequest() }.MessageType;
            optionType = new CustomMessageWrapper { Message = new NoteOptionMessage() }.MessageType;
            resolutionType = ResolutionType.MessageType;
        }
        catch (KeyNotFoundException) { return Envelope.InvalidWrapper; }
        if (messageType == acknowledgementType)
            return Envelope.Acknowledgement;
        if (messageType == noticeType)
            return packet.Length == NoticeBytes ? Envelope.Notice : Envelope.InvalidWrapper;
        if (messageType == recoveryType)
        {
            if (packet.Length < MinimumRecoveryBytes || packet.Length > MinimumRecoveryBytes + NoteRecoveryRequest.MaximumSourcePathBytes)
                return Envelope.InvalidWrapper;
            int pathLength = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(MinimumRecoveryBytes - 4, 4));
            if (pathLength <= 0 || pathLength != packet.Length - MinimumRecoveryBytes)
                return Envelope.InvalidWrapper;
            choiceOwner = BinaryPrimitives.ReadUInt64LittleEndian(packet.AsSpan(45, 8));
            return Envelope.Recovery;
        }
        if (messageType == resolutionType)
        {
            if (packet.Length < MinimumResolutionBytes || packet.Length > MinimumResolutionBytes + NoteRecoveryRequest.MaximumSourcePathBytes)
                return Envelope.InvalidWrapper;
            int pathLength = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(MinimumRecoveryBytes - 4, 4));
            if (pathLength <= 0 || pathLength != packet.Length - MinimumResolutionBytes || packet[^2] is not (1 or 2) || packet[^1] > 1)
                return Envelope.InvalidWrapper;
            choiceOwner = BinaryPrimitives.ReadUInt64LittleEndian(packet.AsSpan(45, 8));
            return packet[^1] == 0 ? Envelope.OwnerResolution : Envelope.ResolutionAcknowledgement;
        }
        if (messageType == optionType)
        {
            if (packet.Length < MinimumOptionBytes || packet.Length > 64)
                return Envelope.InvalidWrapper;
            choiceOwner = BinaryPrimitives.ReadUInt64LittleEndian(packet.AsSpan(29, 8));
            return Envelope.Option;
        }
        if (messageType != choiceType)
            return Envelope.Other;
        if (packet.Length < MinimumChoiceBytes)
            return Envelope.InvalidWrapper;
        choiceOwner = BinaryPrimitives.ReadUInt64LittleEndian(packet.AsSpan(29, 8));
        return Envelope.Choice;
    }
    private static void DispatchResolution(NetMessageBus bus, INetGameService service, ulong senderId, byte[] packet)
    {
        try
        {
            if (!bus.TryDeserializeMessage(packet, out INetMessage? decoded, out ulong? declaredSender) ||
                declaredSender != senderId || decoded is not CustomMessageWrapper { Message: NoteOwnerResolution resolution })
                throw new InvalidDataException("The note resolution packet could not be decoded by the message bus.");
            NoteCommitCoordinator.AcceptOwnerResolution(resolution, senderId, service);
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"Could not process a durable note owner resolution: {ex}");
        }
    }


    [HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.OnPacketReceived))]
    private static class HostReceive
    {
        private static bool Prefix(NetHostGameService __instance, ulong senderId, byte[] packetBytes,
            HandshakeManager ____handshakeManager, NetMessageBus ____messageBus)
        {
            Envelope envelope = Classify(packetBytes, out ulong declaredSender, out ulong owner);
            if (envelope is Envelope.InvalidWrapper or Envelope.Acknowledgement or Envelope.Notice or Envelope.ResolutionAcknowledgement)
                return false;
            if (envelope is Envelope.Choice or Envelope.Option or Envelope.Recovery or Envelope.OwnerResolution)
            {
                if (____handshakeManager.IsHandshaking(senderId) || senderId != declaredSender || senderId != owner)
                    return false;
                NoteProtocolHandshake.RequireUnchanged(markedCard: false, allowLocalCanonicalization: false);
                if (envelope == Envelope.OwnerResolution)
                {
                    DispatchResolution(____messageBus, __instance, senderId, packetBytes);
                    return false;
                }
                if (!CanBufferNote(____messageBus, packetBytes.Length))
                {
                    __instance.DisconnectClient(senderId, NetError.InternalError, now: true,
                        debugReason: "Note message buffer limit exceeded");
                    return false;
                }
                return true;
            }
            if (____handshakeManager.IsHandshaking(senderId))
                return true;
            return NoteChoiceCodec.PermitHostPacket(senderId, packetBytes);
        }
    }

    [HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.OnPacketReceived))]
    private static class ClientReceive
    {
        private static bool Prefix(NetClientGameService __instance, ulong senderId,
            byte[] packetBytes, HandshakeManager ____handshakeManager, NetMessageBus ____messageBus, out bool __state)
        {
            Envelope envelope = Classify(packetBytes, out ulong declaredSender, out _);
            var client = __instance.NetClient;
            __state = client != null && ____handshakeManager.IsHandshaking(client.HostNetId);
            if (envelope is Envelope.InvalidWrapper or Envelope.Recovery or Envelope.OwnerResolution)
                return false;
            if (envelope is Envelope.Acknowledgement or Envelope.Notice or Envelope.Choice or Envelope.Option or Envelope.ResolutionAcknowledgement)
            {
                if (client == null || !client.IsConnected || !__instance.IsConnected ||
                    ____handshakeManager.IsHandshaking(client.HostNetId) || senderId != client.HostNetId ||
                    declaredSender != client.HostNetId ||
                    (envelope == Envelope.Acknowledgement && packetBytes.Length != AcknowledgementBytes))
                    return false;
                NoteProtocolHandshake.RequireUnchanged(markedCard: false, allowLocalCanonicalization: false);
                if (envelope == Envelope.ResolutionAcknowledgement)
                {
                    DispatchResolution(____messageBus, __instance, senderId, packetBytes);
                    return false;
                }
                if (!CanBufferNote(____messageBus, packetBytes.Length))
                {
                    __instance.Disconnect(NetError.InternalError, now: true);
                    return false;
                }
                return true;
            }
            if (client == null || ____handshakeManager.IsHandshaking(client.HostNetId))
                return true;
            return NoteChoiceCodec.PermitClientPacket(senderId, packetBytes, client.HostNetId);
        }

        private static void Postfix(NetClientGameService __instance, ulong senderId, byte[] packetBytes,
            HandshakeManager ____handshakeManager, bool __state)
        {
            var client = __instance.NetClient;
            if (__state || packetBytes.Length == 0 || client == null || !client.IsConnected || !__instance.IsConnected ||
                senderId != client.HostNetId || ____handshakeManager.IsHandshaking(client.HostNetId))
                return;
            byte type = packetBytes[0];
            if (type == MessageTypes.TypeToId<ClientLobbyJoinResponseMessage>() ||
                type == MessageTypes.TypeToId<ClientLoadJoinResponseMessage>() ||
                type == MessageTypes.TypeToId<ClientRejoinResponseMessage>())
                NoteCommitCoordinator.RetryOwnerResolutions(__instance);
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Spire1Events.Persistence;

/// <summary>Resolve a pending slot only from the source owner's actual saved run.</summary>
internal static class NoteRecovery
{
    internal sealed class ForeignSourcePendingException : InvalidOperationException
    {
        internal ForeignSourcePendingException(string message) : base(message) { }
    }

    private static readonly object Gate = new();
    private static readonly AsyncLocal<LoadScope?> CurrentLoad = new();
    private static string? _directory;
    private static NoteSlotStore? _store;

    internal static NoteSlotStore CurrentStore()
    {
        string configured = SaveManager.Instance.GetProfileScopedPath("Spire1Events");
        string directory = Path.GetFullPath(configured.StartsWith("user://", StringComparison.Ordinal)
            ? Godot.ProjectSettings.GlobalizePath(configured) : configured);
        lock (Gate)
        {
            if (_store == null || !string.Equals(_directory, directory, StringComparison.OrdinalIgnoreCase))
            {
                _directory = directory;
                _store = new NoteSlotStore(directory);
            }
            return _store;
        }
    }

    internal static void TryRecoverForRun(IRunState run)
    {
        try
        {
            if (RunManager.Instance.NetService.Type is not (NetGameType.Singleplayer or NetGameType.Host or NetGameType.Client))
                return;
            NoteSlotStore store = CurrentStore();
            store.RecoverInterruptedWrite();
            if (RunManager.Instance.NetService.Type == NetGameType.Client && RunManager.Instance.NetService.IsConnected)
                NoteCommitCoordinator.RetryOwnerResolutions();
            NotePendingExchange? pending = store.ReadPending();
            if (pending == null)
                return;
            if (pending.SlotProfileId != SaveManager.Instance.CurrentProfileId)
                throw new InvalidOperationException("The pending note belongs to a different profile.");
            if (!Guid.TryParseExact(pending.SourceRun, "N", out Guid source) || source == Guid.Empty ||
                pending.SourceRun != source.ToString("N"))
                throw new InvalidDataException("The pending note source run ID is invalid.");
            if (pending.SourceIsLocal)
            {
                ResolveLocal(store, pending, source);
                return;
            }
            var service = RunManager.Instance.NetService;
            if (service.Type != NetGameType.Client || !service.IsConnected || service.NetId != pending.OwnerNetId ||
                service is not INetClientGameService client || client.NetClient.HostNetId != pending.SourceHostNetId ||
                NoteRunIdentity.RequireCurrent(run) != source)
                return;
            Player owner = run.GetPlayer(pending.OwnerNetId)
                ?? throw new InvalidOperationException("The pending note owner is not in this run.");
            NoteCommitCoordinator.RequestRecovery(run, pending.TransactionId, owner, store);
        }
        catch (Exception ex)
        {
            // The journal remains pending until a matching persisted source can be proved.
            MainFile.Logger.Error($"The pending note exchange could not be recovered: {ex}");
        }
    }

    private static void ResolveLocal(NoteSlotStore store, NotePendingExchange pending, Guid source)
    {
        if (pending.SlotProfileId != SaveManager.Instance.CurrentProfileId)
            throw new InvalidOperationException("The pending note belongs to a different profile.");
        NoteSavedSnapshot.WithCurrentPrimaryEvidence(pending.SourceIsMultiplayer, evidence =>
        {
            SerializableRun persisted = evidence.Run;
            if (evidence.ProfileId != pending.SourceProfileId || evidence.RelativePath != pending.SourcePath ||
                NoteRunReceipt.GetRunId(persisted) != source ||
                !persisted.Players.Any(player => player.NetId == pending.OwnerNetId))
                throw new InvalidOperationException("The saved source run is unavailable or belongs to another exchange.");
            if (!NoteRunReceipt.Contains(persisted, pending.TransactionId))
                throw new InvalidOperationException("A source without a receipt needs verified load provenance before aborting.");
            if (pending.OutgoingCardJson == null ||
                !HasCommittedRecord(store.ReadHostSource(pending.TransactionId, pending.SourceRun, pending.OwnerNetId),
                    pending.SourceRun, pending.OwnerNetId, pending.SourceBeforeSha256, evidence, pending.SourceIsMultiplayer))
                throw new InvalidOperationException("The saved source does not prove the pending note deck.");
            store.ResolveFromSavedSource(pending.TransactionId, pending.SourceRun, proofPresent: true);
            return true;
        });
    }

    private static bool HasCommittedRecord(NoteHostSource? record, string sourceRun, ulong ownerNetId,
        string sourceBeforeSha256, NotePrimaryEvidence evidence, bool multiplayer)
    {
        return record != null && record.SourceRun == sourceRun && record.OwnerNetId == ownerNetId &&
            record.SourceBeforeSha256 == sourceBeforeSha256 && record.SourceProfileId == evidence.ProfileId &&
            record.SourcePath == evidence.RelativePath && record.SourceIsMultiplayer == multiplayer &&
            record.CommitReceipt != null && record.CommitWrittenSha256 != null &&
            NoteRunReceipt.GetRunId(evidence.Run)?.ToString("N") == sourceRun &&
            evidence.Run.Players.Any(player => player.NetId == ownerNetId) &&
            NoteRunReceipt.SavedToken(evidence.Run, record.TransactionId) == record.CommitReceipt;
    }

    internal static void RecordHostWritten(NotePrimaryEvidence evidence, bool multiplayer,
        NoteSlotStore.SourceLoadGuard? writeGuard, IReadOnlyList<Guid> progress)
    {
        Guid? runId = NoteRunReceipt.GetRunId(evidence.Run);
        if (!runId.HasValue)
        {
            if (progress.Count != 0)
                throw new InvalidOperationException("The saved note progress has no run identity.");
            return;
        }
        string sourceRun = runId.Value.ToString("N");
        LoadScope? scope = CurrentLoad.Value;
        NoteSlotStore.SourceLoadGuard guard = scope is { Active: true } ? scope.Guard :
            writeGuard ?? throw new InvalidOperationException("The saved note source has no slot guard.");
        List<NoteHostCommit>? commits = null;
        foreach (NoteHostSource record in guard.HostSources)
        {
            if (record.SourceRun != sourceRun || record.SourceProfileId != evidence.ProfileId ||
                record.SourcePath != evidence.RelativePath || record.SourceIsMultiplayer != multiplayer)
                continue;
            string? token = NoteRunReceipt.SavedToken(evidence.Run, record.TransactionId);
            if (progress.Contains(record.TransactionId) &&
                (record.AbortWrittenSha256 == null || token != null ||
                 !evidence.Run.Players.Any(player => player.NetId == record.OwnerNetId)))
                throw new InvalidOperationException("The saved note progress lost its owner or abort state.");
            if (record.CommitReceipt != null)
            {
                if (token != record.CommitReceipt)
                    throw new InvalidOperationException("A saved source lost or changed a committed note receipt.");
                continue;
            }
            if (token == null)
                continue;
            if (record.AbortWrittenSha256 != null ||
                !NoteRunReceipt.MatchesSavedDeck(evidence.Run, record.TransactionId, record.OwnerNetId))
                throw new InvalidOperationException("The saved source does not prove the host note commit.");
            (commits ??= new List<NoteHostCommit>()).Add(new NoteHostCommit(record.TransactionId, record.OwnerNetId, token));
        }
        guard.RecordHostCommits(sourceRun, evidence.ProfileId, evidence.RelativePath, multiplayer, evidence.Sha256,
            commits ?? (IReadOnlyList<NoteHostCommit>)Array.Empty<NoteHostCommit>());
        if (progress.Count != 0)
            guard.ConfirmHostProgress(progress, sourceRun, evidence.ProfileId, evidence.RelativePath, multiplayer,
                evidence.Sha256, NoteLoadProvenance.FingerprintSource(evidence.Run));
    }

    internal static bool HasCommittedWritten(Guid transactionId, NotePrimaryEvidence evidence, bool multiplayer)
    {
        Guid? runId = NoteRunReceipt.GetRunId(evidence.Run);
        if (!runId.HasValue)
            return false;
        foreach (NoteHostSource source in CurrentStore().ReadHostSources())
            if (source.TransactionId == transactionId &&
                HasCommittedRecord(source, runId.Value.ToString("N"), source.OwnerNetId,
                    source.SourceBeforeSha256, evidence, multiplayer))
                return true;
        return false;
    }

    internal static bool HasVerifiedCommittedSource(IRunState run, Guid transactionId, Guid sourceRun,
        ulong ownerNetId, string sourceBeforeSha256, int sourceProfileId, string sourcePath)
    {
        if (!ReferenceEquals(RunManager.Instance.State, run) || RunManager.Instance.NetService.Type != NetGameType.Host ||
            NoteRunReceipt.GetRunId(run) != sourceRun || run.GetPlayer(ownerNetId) == null)
            return false;
        return NoteSavedSnapshot.WithCurrentPrimaryEvidence(true, evidence =>
        {
            NoteHostSource? record = CurrentStore().ReadHostSource(transactionId, sourceRun.ToString("N"), ownerNetId);
            return record?.CommitReceipt != null && record.SourceHostNetId == RunManager.Instance.NetService.NetId &&
                NoteRunReceipt.StateToken(run, transactionId) == record.CommitReceipt &&
                evidence.ProfileId == sourceProfileId && evidence.RelativePath == sourcePath &&
                HasCommittedRecord(record, sourceRun.ToString("N"), ownerNetId, sourceBeforeSha256, evidence, multiplayer: true);
        });
    }

    private static NoteSlotStore.SourceLoadGuard GuardLoadedSource(SerializableRun save, IRunState state,
        ulong localOwner, bool multiplayer, bool sourceAuthority, out NoteLoadProvenance.Proof? proof,
        out List<Guid> hostTransactions)
    {
        NoteSlotStore store = CurrentStore();
        store.RecoverInterruptedWrite();
        NotePendingExchange? beforeLoad = store.ReadPending();
        if (sourceAuthority && beforeLoad is { SourceIsLocal: true } && beforeLoad.SourceIsMultiplayer == multiplayer &&
            Guid.TryParseExact(beforeLoad.SourceRun, "N", out Guid beforeSource))
        {
            try { ResolveLocal(store, beforeLoad, beforeSource); }
            catch (Exception ex)
            {
                // No matching receipt is not proof of an abort; the load chain below must prove it.
                MainFile.Logger.Error($"The pending note was not resolved from a saved receipt: {ex.Message}");
            }
        }
        NoteSlotStore.SourceLoadGuard guard = store.BeginSourceLoad();
        try
        {
            int slotProfileId = SaveManager.Instance.CurrentProfileId;
            if (guard.Pending != null && guard.Pending.SlotProfileId != slotProfileId)
                throw new InvalidOperationException("The pending note belongs to a different profile.");
            if (sourceAuthority)
            {
                RequireSourceIdentity(NoteRunReceipt.GetRunId(save), guard.Pending, guard.HostSources, slotProfileId, multiplayer);
                RequireSourceOwnerResolution(NoteRunReceipt.GetRunId(save), guard.Pending, guard.HostSources, slotProfileId, multiplayer);
                string expectedPath = MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.GetRunSavePath(slotProfileId, multiplayer
                    ? MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.multiplayerRunSaveFileName
                    : MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.runSaveFileName);
                string? loadedRun = NoteRunReceipt.GetRunId(save)?.ToString("N");
                foreach (NoteHostSource source in guard.HostSources)
                    if (!source.CancelledBeforeReservation && !source.OwnerResolved && source.SourceRun == loadedRun &&
                        source.SourceProfileId == slotProfileId && source.SourcePath == expectedPath &&
                        source.SourceIsMultiplayer == multiplayer && source.SourceHostNetId != localOwner)
                        throw new InvalidOperationException("The unresolved note source belongs to another host.");
                ValidateHostTerminals(save, guard.HostSources, slotProfileId, multiplayer);
            }
            NoteLoadProvenance.Proof? candidate = NoteLoadProvenance.For(save);
            try
            {
                if (candidate == null || candidate.Multiplayer != multiplayer || candidate.ProfileId != slotProfileId ||
                    save.NumReloads != candidate.NumReloads || !candidate.Matches(save) || !candidate.Matches(state, save) ||
                    !ReferenceEquals(AccessTools.Field(typeof(SaveManager), "_saveStore")?.GetValue(SaveManager.Instance), candidate.Store) ||
                    !NoteSavedSnapshot.WithLoadedSourceEvidence(candidate, FindCheckpoint(guard, candidate, sourceAuthority), preserveTemporary: false, evidence =>
                        evidence.ProfileId == candidate.ProfileId && evidence.RelativePath == candidate.ParsedPath &&
                        evidence.Sha256 == candidate.Sha256 && candidate.MatchesSource(evidence.Run)))
                    candidate = null;
            }
            catch (Exception ex)
            {
                MainFile.Logger.Error($"Could not verify the loaded note source: {ex}");
                candidate = null;
            }
            proof = candidate;
            if (sourceAuthority && guard.Pending is { SourceIsLocal: true } pending && pending.SourceIsMultiplayer == multiplayer &&
                (pending.OwnerNetId != localOwner ||
                 (!HasPendingCommitCandidate(guard, pending, proof, save, state) &&
                  (proof == null || proof.RunId?.ToString("N") != pending.SourceRun || !AcceptsReloadSource(pending, proof) ||
                   proof.ProfileId != pending.SourceProfileId || proof.Path != pending.SourcePath ||
                   NoteRunReceipt.Contains(save, pending.TransactionId) || NoteRunReceipt.Contains(state, pending.TransactionId)))))
                throw new InvalidOperationException("The pending note source lacks verified primary load provenance.");
            hostTransactions = sourceAuthority ? CollectHostReloads(guard.HostSources, save, proof, slotProfileId, multiplayer) : new List<Guid>();
            Guid? id = NoteRunReceipt.GetRunId(save);
            foreach (NoteCommittedExchange receipt in guard.Receipts)
            {
                if (receipt.SlotProfileId != slotProfileId)
                    throw new InvalidOperationException("A note receipt belongs to a different profile.");
                if (receipt.OwnerNetId != localOwner || receipt.SourceIsMultiplayer != multiplayer)
                    continue;
                if (!id.HasValue)
                    throw new InvalidOperationException("The loaded run has no identity to rule out a note rollback.");
                if (receipt.SourceRun == id.Value.ToString("N") && !NoteRunReceipt.Contains(save, receipt.TransactionId))
                    throw new InvalidOperationException("The loaded run predates a committed note exchange.");
            }
            foreach (NoteAbortedExchange aborted in guard.Aborted)
            {
                if (aborted.SlotProfileId != slotProfileId)
                    throw new InvalidOperationException("A cancelled note belongs to a different profile.");
                if (aborted.OwnerNetId == localOwner && aborted.SourceIsMultiplayer == multiplayer &&
                    id.HasValue && aborted.SourceRun == id.Value.ToString("N") &&
                    NoteRunReceipt.Contains(save, aborted.TransactionId))
                    throw new InvalidOperationException("The loaded run contains a cancelled note exchange.");
            }
            return guard;
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    private static bool HasPendingCommitCandidate(NoteSlotStore.SourceLoadGuard guard, NotePendingExchange pending,
        NoteLoadProvenance.Proof? proof, SerializableRun save, IRunState state)
    {
        if (proof == null || proof.ParsedPath != proof.Path || pending.OutgoingCardJson == null ||
            pending.SourceRun != proof.RunId?.ToString("N") || pending.SourceProfileId != proof.ProfileId ||
            pending.SourcePath != proof.Path || pending.SourceIsMultiplayer != proof.Multiplayer ||
            !NoteRunReceipt.MatchesSavedDeck(save, pending.TransactionId, pending.OwnerNetId))
            return false;
        string? token = NoteRunReceipt.SavedToken(save, pending.TransactionId);
        if (token == null || NoteRunReceipt.StateToken(state, pending.TransactionId) != token)
            return false;
        return guard.HostSources.Any(source => source.TransactionId == pending.TransactionId &&
            source.SourceRun == pending.SourceRun && source.OwnerNetId == pending.OwnerNetId &&
            source.SourceBeforeSha256 == pending.SourceBeforeSha256 && source.SourceProfileId == pending.SourceProfileId &&
            source.SourcePath == pending.SourcePath && source.SourceIsMultiplayer == pending.SourceIsMultiplayer &&
            !source.CancelledBeforeReservation && source.AbortWrittenSha256 == null &&
            (source.CommitReceipt == null || source.CommitReceipt == token));
    }

    private static void RequireSourceIdentity(Guid? runId, NotePendingExchange? pending,
        IReadOnlyList<NoteHostSource> sources, int profileId, bool multiplayer)
    {
        if (runId.HasValue)
            return;
        string path = MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.GetRunSavePath(profileId, multiplayer
            ? MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.multiplayerRunSaveFileName
            : MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.runSaveFileName);
        if (pending != null && pending.SlotProfileId == profileId && pending.SourceProfileId == profileId &&
            pending.SourceIsMultiplayer == multiplayer && pending.SourcePath == path)
            throw new InvalidOperationException("A source without a note run identity cannot replace a pending exchange.");
        foreach (NoteHostSource source in sources)
            if (!source.CancelledBeforeReservation && source.SourceProfileId == profileId &&
                source.SourceIsMultiplayer == multiplayer && source.SourcePath == path)
                throw new InvalidOperationException("A source without a note run identity cannot replace a recorded exchange.");
    }

    private static void RequireSourceOwnerResolution(Guid? runId, NotePendingExchange? pending,
        IReadOnlyList<NoteHostSource> sources, int profileId, bool multiplayer)
    {
        string path = MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.GetRunSavePath(profileId, multiplayer
            ? MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.multiplayerRunSaveFileName
            : MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.runSaveFileName);
        string? run = runId?.ToString("N");
        if (pending != null && pending.SlotProfileId == profileId && pending.SourceProfileId == profileId &&
            pending.SourcePath == path && pending.SourceIsMultiplayer == multiplayer && pending.SourceRun != run)
            throw new ForeignSourcePendingException("Another run still owns the source of a pending note exchange.");
        foreach (NoteHostSource source in sources)
            if (!source.CancelledBeforeReservation && !source.OwnerResolved && source.SourceProfileId == profileId &&
                source.SourcePath == path && source.SourceIsMultiplayer == multiplayer && source.SourceRun != run)
                throw new ForeignSourcePendingException("Another run still owns the source needed by an unresolved note exchange.");
    }

    internal static bool CanStartNewRun(bool multiplayer)
    {
        try
        {
            int profileId = SaveManager.Instance.CurrentProfileId;
            string path = MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.GetRunSavePath(profileId, multiplayer
                ? MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.multiplayerRunSaveFileName
                : MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.runSaveFileName);
            using NoteSlotStore.SourceLoadGuard guard = CurrentStore().BeginSourceLoad();
            if (SaveManager.Instance.CurrentProfileId != profileId)
                return false;
            NotePendingExchange? pending = guard.Pending;
            if (pending != null && pending.SlotProfileId == profileId && pending.SourceProfileId == profileId &&
                pending.SourcePath == path && pending.SourceIsMultiplayer == multiplayer)
                return false;
            foreach (NoteHostSource source in guard.HostSources)
                if (!source.CancelledBeforeReservation && !source.OwnerResolved && source.SourceProfileId == profileId &&
                    source.SourcePath == path && source.SourceIsMultiplayer == multiplayer)
                    return false;
            return true;
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"Could not inspect note sources before starting a run: {ex}");
            return false;
        }
    }

    internal static void RequireLegacyIdentitySafe(bool multiplayer)
    {
        NoteSlotStore store = CurrentStore();
        store.RecoverInterruptedWrite();
        using NoteSlotStore.SourceLoadGuard guard = store.BeginSourceLoad();
        RequireSourceIdentity(null, guard.Pending, guard.HostSources, SaveManager.Instance.CurrentProfileId, multiplayer);
    }

    private static void ValidateHostTerminals(SerializableRun save, IReadOnlyList<NoteHostSource> sources,
        int profileId, bool multiplayer)
    {
        string? run = NoteRunReceipt.GetRunId(save)?.ToString("N");
        string path = MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.GetRunSavePath(profileId, multiplayer
            ? MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.multiplayerRunSaveFileName
            : MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.runSaveFileName);
        foreach (NoteHostSource source in sources)
        {
            if (source.SourceRun != run || source.SourceProfileId != profileId || source.SourcePath != path ||
                source.SourceIsMultiplayer != multiplayer)
                continue;
            string? token = NoteRunReceipt.SavedToken(save, source.TransactionId);
            if (source.CommitReceipt != null && token != source.CommitReceipt)
                throw new InvalidOperationException("The loaded source predates a committed host note exchange.");
            if (source.AbortWrittenSha256 != null && token != null)
                throw new InvalidOperationException("The loaded source contains an aborted host note exchange.");
        }
    }

    private static bool AcceptsHostSource(NoteHostSource source, NoteLoadProvenance.Proof proof)
    {
        if (source.AbortWrittenSha256 != null)
        {
            string confirmed = source.ProgressConfirmedSha256 ?? source.AbortWrittenSha256;
            bool input = proof.Sha256 == source.ProgressInputSha256 &&
                (proof.SourceFingerprint == source.ProgressInputFingerprint || proof.RunFingerprint == source.ProgressInputFingerprint);
            bool output = proof.Sha256 == source.ProgressOutputSha256 &&
                (proof.SourceFingerprint == source.ProgressOutputFingerprint || proof.RunFingerprint == source.ProgressOutputFingerprint);
            return proof.Sha256 == confirmed || input || output;
        }
        bool original = proof.Sha256 == source.SourceBeforeSha256 && proof.SourceFingerprint == source.SourceFingerprint;
        bool checkpoint = source.ReloadRunFingerprint == proof.RunFingerprint &&
            (proof.Sha256 == source.ReloadInputSha256 || proof.Sha256 == source.ReloadOutputSha256);
        return original || checkpoint;
    }

    private static List<Guid> CollectHostReloads(IReadOnlyList<NoteHostSource> sources, SerializableRun save,
        NoteLoadProvenance.Proof? proof, int profileId, bool multiplayer)
    {
        var transactions = new List<Guid>();
        string? run = NoteRunReceipt.GetRunId(save)?.ToString("N");
        string expectedPath = MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.GetRunSavePath(profileId, multiplayer
            ? MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.multiplayerRunSaveFileName
            : MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.runSaveFileName);
        foreach (NoteHostSource source in sources)
        {
            if (source.CancelledBeforeReservation || source.OwnerResolved || source.SourceRun != run ||
                source.SourceProfileId != profileId || source.SourceIsMultiplayer != multiplayer ||
                source.SourcePath != expectedPath || source.CommitReceipt != null)
                continue;
            string? token = NoteRunReceipt.SavedToken(save, source.TransactionId);
            if (token != null)
            {
                if (proof == null || !NoteRunReceipt.MatchesSavedDeck(save, source.TransactionId, source.OwnerNetId))
                    throw new InvalidOperationException("The loaded source has an unverified note receipt.");
                continue;
            }
            if (proof != null && save.Players.Any(player => player.NetId == source.OwnerNetId) && AcceptsHostSource(source, proof))
                transactions.Add(source.TransactionId);
            else
                throw new InvalidOperationException("The loaded source cannot account for a host note anchor or its confirmed progress.");
        }
        return transactions;
    }

    private static NoteReloadCheckpoint? FindCheckpoint(NoteSlotStore.SourceLoadGuard guard,
        NoteLoadProvenance.Proof proof, bool sourceAuthority)
    {
        if (guard.Pending is { SourceIsLocal: true } pending && pending.SourceRun == proof.RunId?.ToString("N") &&
            pending.SourceIsMultiplayer == proof.Multiplayer && pending.ReloadInputSha256 == proof.Sha256 &&
            pending.ReloadOutputSha256 != null && pending.ReloadRunFingerprint != null)
            return new NoteReloadCheckpoint(pending.TransactionId, pending.SourceProfileId, pending.SourcePath,
                pending.ReloadInputSha256, pending.ReloadOutputSha256, pending.ReloadRunFingerprint);
        if (sourceAuthority)
            foreach (NoteHostSource source in guard.HostSources)
                if (!source.CancelledBeforeReservation && source.AbortWrittenSha256 != null &&
                    source.SourceRun == proof.RunId?.ToString("N") && source.SourceIsMultiplayer == proof.Multiplayer &&
                    source.ProgressInputSha256 == proof.Sha256 && source.ProgressOutputSha256 != null &&
                    source.ProgressInputFingerprint != null)
                    return new NoteReloadCheckpoint(source.TransactionId, source.SourceProfileId, source.SourcePath,
                        source.ProgressInputSha256, source.ProgressOutputSha256, source.ProgressInputFingerprint);
        if (sourceAuthority)
            foreach (NoteHostSource source in guard.HostSources)
                if (!source.CancelledBeforeReservation && source.SourceRun == proof.RunId?.ToString("N") &&
                    source.SourceIsMultiplayer == proof.Multiplayer && source.ReloadInputSha256 == proof.Sha256 &&
                    source.ReloadOutputSha256 != null && source.ReloadRunFingerprint != null)
                    return new NoteReloadCheckpoint(source.TransactionId, source.SourceProfileId, source.SourcePath,
                        source.ReloadInputSha256, source.ReloadOutputSha256, source.ReloadRunFingerprint);
        return null;
    }

    private static bool AcceptsReloadSource(NotePendingExchange pending, NoteLoadProvenance.Proof proof)
    {
        if (pending.ReloadRunFingerprint != null && pending.ReloadRunFingerprint != proof.RunFingerprint)
            return false;
        return proof.Sha256 == pending.SourceBeforeSha256 ||
            (pending.ReloadRunFingerprint != null &&
             (proof.Sha256 == pending.ReloadInputSha256 || proof.Sha256 == pending.ReloadOutputSha256));
    }


    private sealed class LoadScope : IDisposable
    {
        internal readonly NoteSlotStore.SourceLoadGuard Guard;
        internal readonly SerializableRun Save;
        internal readonly IRunState State;
        internal readonly NoteLoadProvenance.Proof? Proof;
        internal readonly List<Guid> HostTransactions;
        internal readonly bool SourceAuthority;
        internal readonly LoadScope? Previous;
        internal bool Active = true;
        internal bool Incrementing;
        internal bool ReloadIssued;
        internal string? ExpectedReloadSha256;
        internal string? ReloadSha256;

        internal LoadScope(NoteSlotStore.SourceLoadGuard guard, SerializableRun save, IRunState state,
            NoteLoadProvenance.Proof? proof, List<Guid> hostTransactions, bool sourceAuthority)
        {
            Guard = guard;
            Save = save;
            State = state;
            Proof = proof;
            HostTransactions = hostTransactions;
            SourceAuthority = sourceAuthority;
            Previous = CurrentLoad.Value;
            CurrentLoad.Value = this;
        }

        public void Dispose()
        {
            Active = false;
            Guard.Dispose();
        }
    }

    internal static NoteSlotStore.SourceLoadGuard? BeginSourceWrite() =>
        CurrentLoad.Value is { Active: true } ? null : CurrentStore().BeginSourceLoad();

    internal static IReadOnlyList<Guid> CheckSourceWrite(SerializableRun save, bool multiplayer,
        NoteSlotStore.SourceLoadGuard? writeGuard)
    {
        LoadScope? scope = CurrentLoad.Value;
        if (scope is { Active: true })
        {
            if (scope.SourceAuthority)
            {
                RequireSourceIdentity(NoteRunReceipt.GetRunId(save), scope.Guard.Pending, scope.Guard.HostSources,
                    SaveManager.Instance.CurrentProfileId, multiplayer);
                RequireSourceOwnerResolution(NoteRunReceipt.GetRunId(save), scope.Guard.Pending, scope.Guard.HostSources,
                    SaveManager.Instance.CurrentProfileId, multiplayer);
                ValidateHostTerminals(save, scope.Guard.HostSources, SaveManager.Instance.CurrentProfileId, multiplayer);
            }
            NotePendingExchange? lockedPending = scope.Guard.Pending;
            bool localPending = scope.SourceAuthority && lockedPending is { SourceIsLocal: true } && lockedPending.SourceIsMultiplayer == multiplayer;
            bool blocks = localPending || scope.HostTransactions.Count != 0;
            NoteLoadProvenance.Proof? proof = scope.Proof;
            bool reload = proof != null && scope.Incrementing && !scope.ReloadIssued &&
                ReferenceEquals(save, scope.Save) && proof.Multiplayer == multiplayer &&
                SaveManager.Instance.CurrentProfileId == proof.ProfileId &&
                save.NumReloads == checked(proof.NumReloads + 1) && proof.Matches(save) &&
                NoteSavedSnapshot.WithLoadedSourceEvidence(proof, FindCheckpoint(scope.Guard, proof, scope.SourceAuthority), preserveTemporary: true, evidence =>
                    evidence.ProfileId == proof.ProfileId && evidence.RelativePath == proof.ParsedPath &&
                    evidence.Sha256 == proof.Sha256 && proof.MatchesSource(evidence.Run));
            if (reload)
            {
                string expectedSha256 = Convert.ToHexString(SHA256.HashData(
                    JsonSerializer.SerializeToUtf8Bytes(save, JsonSerializationUtility.GetTypeInfo<SerializableRun>())));
                if (!proof!.Matches(save) || save.NumReloads != checked(proof.NumReloads + 1))
                    throw new InvalidOperationException("The source reload changed while its write was prepared.");
                if (scope.HostTransactions.Count != 0)
                    scope.Guard.PrepareHostReload(scope.HostTransactions, proof.RunId!.Value.ToString("N"),
                        proof.ProfileId, proof.Path, proof.Multiplayer, proof.Sha256, expectedSha256,
                        proof.SourceFingerprint, proof.RunFingerprint);
                if (localPending && !HasPendingCommitCandidate(scope.Guard, lockedPending!, proof, save, scope.State))
                    scope.Guard.PrepareReload(lockedPending!.TransactionId, lockedPending.SourceRun,
                        proof.Sha256, expectedSha256, proof.RunFingerprint);
                scope.ExpectedReloadSha256 = expectedSha256;
                scope.ReloadIssued = true;
                return Array.Empty<Guid>();
            }
            if (blocks)
                throw new InvalidOperationException("Only the verified source reload may write while a note exchange is pending.");
            return Array.Empty<Guid>();
        }
        NoteSlotStore.SourceLoadGuard guard = writeGuard
            ?? throw new InvalidOperationException("The note source write has no slot guard.");
        IReadOnlyList<NoteHostSource> sources = guard.HostSources;
        NotePendingExchange? pending = guard.Pending;
        int profileId = SaveManager.Instance.CurrentProfileId;
        Guid? runId = NoteRunReceipt.GetRunId(save);
        string? sourceRun = runId?.ToString("N");
        string path = MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.GetRunSavePath(profileId, multiplayer
            ? MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.multiplayerRunSaveFileName
            : MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager.runSaveFileName);
        RequireSourceIdentity(runId, pending, sources, profileId, multiplayer);
        RequireSourceOwnerResolution(runId, pending, sources, profileId, multiplayer);
        ValidateHostTerminals(save, sources, profileId, multiplayer);
        List<Guid>? progress = null;
        foreach (NoteHostSource source in sources)
        {
            if (source.CancelledBeforeReservation || source.OwnerResolved || source.SourceRun != sourceRun ||
                source.SourceProfileId != profileId || source.SourcePath != path || source.SourceIsMultiplayer != multiplayer)
                continue;
            if (RunManager.Instance.NetService.Type is not (NetGameType.Singleplayer or NetGameType.Host) ||
                RunManager.Instance.NetService.NetId != source.SourceHostNetId)
                throw new InvalidOperationException("The unresolved note source belongs to another host.");
            if (source.CommitReceipt != null)
                continue;
            if (source.AbortWrittenSha256 != null)
            {
                if (!save.Players.Any(player => player.NetId == source.OwnerNetId) ||
                    NoteRunReceipt.SavedToken(save, source.TransactionId) != null)
                    throw new InvalidOperationException("The advancing note source lost its authority, owner, or abort state.");
                (progress ??= new List<Guid>()).Add(source.TransactionId);
            }
            else if (!NoteRunReceipt.MatchesSavedDeck(save, source.TransactionId, source.OwnerNetId))
                throw new InvalidOperationException("The unresolved host note source cannot be overwritten.");
        }
        if (pending is { SourceIsLocal: true } && pending.SourceIsMultiplayer == multiplayer)
        {
            NoteHostSource? committed = sources.FirstOrDefault(item => item.TransactionId == pending.TransactionId &&
                item.SourceRun == pending.SourceRun && item.OwnerNetId == pending.OwnerNetId &&
                item.SourceBeforeSha256 == pending.SourceBeforeSha256 && item.SourceProfileId == pending.SourceProfileId &&
                item.SourcePath == pending.SourcePath && item.SourceIsMultiplayer == multiplayer && item.CommitReceipt != null &&
                NoteRunReceipt.SavedToken(save, pending.TransactionId) == item.CommitReceipt);
            if (pending.SlotProfileId != profileId || sourceRun != pending.SourceRun || pending.OutgoingCardJson == null ||
                (!NoteRunReceipt.MatchesSavedDeck(save, pending.TransactionId, pending.OwnerNetId) && committed == null))
                throw new InvalidOperationException("The pending note source cannot be overwritten before recovery.");
        }
        if (progress == null)
            return Array.Empty<Guid>();
        IRunState live = RunManager.Instance.State
            ?? throw new InvalidOperationException("The advancing note source has no live run state.");
        if (runId == null || NoteRunReceipt.GetRunId(live) != runId || !NoteLoadProvenance.MatchesLiveState(save, live))
            throw new InvalidOperationException("The advancing note snapshot does not match the live run state.");
        foreach (NoteHostSource source in sources)
            if (progress.Contains(source.TransactionId) &&
                (live.GetPlayer(source.OwnerNetId) == null || NoteRunReceipt.StateToken(live, source.TransactionId) != null))
                throw new InvalidOperationException("The live note source lost an owner or contains an aborted receipt.");
        string outputSha256 = Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(save, JsonSerializationUtility.GetTypeInfo<SerializableRun>())));
        string outputFingerprint = NoteLoadProvenance.FingerprintSource(save);
        NoteSavedSnapshot.WithCurrentPrimaryEvidence(multiplayer, evidence =>
        {
            if (evidence.ProfileId != profileId || evidence.RelativePath != path ||
                NoteRunReceipt.GetRunId(evidence.Run) != runId)
                throw new InvalidOperationException("The current note source belongs to another run or profile.");
            foreach (NoteHostSource source in sources)
                if (progress.Contains(source.TransactionId) &&
                    (!evidence.Run.Players.Any(player => player.NetId == source.OwnerNetId) ||
                     NoteRunReceipt.SavedToken(evidence.Run, source.TransactionId) != null))
                    throw new InvalidOperationException("The current note source lost an owner or contains an aborted receipt.");
            guard.PrepareHostProgress(progress, sourceRun!, profileId, path, multiplayer, evidence.Sha256, outputSha256,
                NoteLoadProvenance.FingerprintSource(evidence.Run), outputFingerprint);
            return true;
        });
        return progress;
    }

    internal static bool NeedsReloadEvidence(SerializableRun save) =>
        CurrentLoad.Value is { Active: true, ReloadIssued: true } scope && ReferenceEquals(scope.Save, save);

    internal static void RecordReloadWritten(SerializableRun save, NotePrimaryEvidence written)
    {
        LoadScope? scope = CurrentLoad.Value;
        NoteLoadProvenance.Proof? proof = scope?.Proof;
        if (scope is not { Active: true, ReloadIssued: true } || proof == null ||
            !ReferenceEquals(scope.Save, save) || written.ProfileId != proof.ProfileId ||
            written.RelativePath != proof.Path || written.Sha256 != scope.ExpectedReloadSha256 ||
            written.Run.NumReloads != checked(proof.NumReloads + 1) ||
            !proof.Matches(save) || !proof.Matches(written.Run))
            return;
        if (scope.Guard.Pending is { SourceIsLocal: true } pending && pending.SourceIsMultiplayer == proof.Multiplayer &&
            NoteRunReceipt.Contains(written.Run, pending.TransactionId) &&
            !HasPendingCommitCandidate(scope.Guard, pending, proof, save, scope.State))
            return;
        scope.ReloadSha256 = written.Sha256;
    }

    private static async Task FinishIncrement(Task operation, LoadScope scope)
    {
        try { await operation; }
        finally { scope.Incrementing = false; }
    }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.IncrementNumReloads))]
    private static class BindReloadWrite
    {
        private static void Prefix(SerializableRun save, NetGameType type, out LoadScope? __state)
        {
            __state = CurrentLoad.Value;
            if (__state is not { Active: true, Proof: not null } || !ReferenceEquals(__state.Save, save) ||
                (__state.Proof.Multiplayer ? type != NetGameType.Host : type != NetGameType.Singleplayer))
            {
                __state = null;
                return;
            }
            if (__state.Incrementing || __state.ReloadIssued)
                throw new InvalidOperationException("The source reload was already started.");
            __state.Incrementing = true;
        }

        private static void Postfix(LoadScope? __state, ref Task __result)
        {
            if (__state != null)
                __result = FinishIncrement(__result, __state);
        }

        private static Exception? Finalizer(Exception? __exception, LoadScope? __state)
        {
            if (__exception != null && __state != null)
                __state.Incrementing = false;
            return __exception;
        }
    }

    private static async Task HoldUntilLoaded(Task load, LoadScope scope)
    {
        try
        {
            await load;
            NoteLoadProvenance.Proof? proof = scope.Proof;
            NotePendingExchange? pending = scope.Guard.Pending;
            bool pendingLocal = pending is { SourceIsLocal: true } &&
                proof != null && pending.SourceIsMultiplayer == proof.Multiplayer;
            if (proof == null || !scope.ReloadIssued || scope.ReloadSha256 == null ||
                !proof.Matches(scope.Save) || !proof.Matches(scope.State, scope.Save))
            {
                if (pendingLocal || scope.HostTransactions.Count != 0)
                    throw new InvalidOperationException("The pending note reload did not complete with a verified host save.");
                return;
            }
            bool verified = NoteSavedSnapshot.WithCurrentPrimaryEvidence(proof.Multiplayer, evidence =>
            {
                if (evidence.ProfileId != proof.ProfileId || evidence.RelativePath != proof.Path ||
                    evidence.Sha256 != scope.ReloadSha256 ||
                    evidence.Run.NumReloads != checked(proof.NumReloads + 1) || !proof.Matches(evidence.Run))
                    return false;
                foreach (Guid transactionId in scope.HostTransactions)
                    if (NoteRunReceipt.Contains(scope.Save, transactionId) || NoteRunReceipt.Contains(scope.State, transactionId) ||
                        NoteRunReceipt.Contains(evidence.Run, transactionId))
                        return false;
                if (scope.HostTransactions.Count != 0)
                    scope.Guard.ProveHostAbort(scope.HostTransactions, proof.RunId!.Value.ToString("N"),
                        proof.ProfileId, proof.Path, proof.Multiplayer, evidence.Sha256);
                if (pendingLocal)
                {
                    if (HasPendingCommitCandidate(scope.Guard, pending!, proof, scope.Save, scope.State))
                    {
                        NoteHostSource? terminal = scope.Guard.HostSources.FirstOrDefault(source =>
                            source.TransactionId == pending.TransactionId && source.OwnerNetId == pending.OwnerNetId &&
                            source.SourceRun == pending.SourceRun);
                        if (!HasCommittedRecord(terminal, pending.SourceRun, pending.OwnerNetId,
                            pending.SourceBeforeSha256, evidence, pending.SourceIsMultiplayer))
                            return false;
                        scope.Guard.CommitPending(pending.TransactionId, pending.SourceRun);
                    }
                    else
                    {
                        if (NoteRunReceipt.Contains(scope.Save, pending!.TransactionId) ||
                            NoteRunReceipt.Contains(scope.State, pending.TransactionId) ||
                            NoteRunReceipt.Contains(evidence.Run, pending.TransactionId))
                            return false;
                        scope.Guard.AbortPending(pending.TransactionId, pending.SourceRun);
                    }
                }
                return true;
            });
            if (!verified)
            {
                if (pendingLocal || scope.HostTransactions.Count != 0)
                    throw new InvalidOperationException("The pending note reload changed before it could be resolved.");
                return;
            }
        }
        finally { scope.Dispose(); }
    }

    internal static bool HasVerifiedUnmodifiedReload(IRunState run, Guid transactionId, Guid sourceRun,
        ulong ownerNetId, string sourceBeforeSha256, int sourceProfileId, string sourcePath)
    {
        if (!ReferenceEquals(RunManager.Instance.State, run) || RunManager.Instance.NetService.Type != NetGameType.Host ||
            NoteRunReceipt.GetRunId(run) != sourceRun || run.GetPlayer(ownerNetId) == null ||
            NoteRunReceipt.StateToken(run, transactionId) != null)
            return false;
        return NoteSavedSnapshot.WithCurrentPrimaryEvidence(true, evidence =>
        {
            NoteHostSource? record = CurrentStore().ReadHostSource(transactionId, sourceRun.ToString("N"), ownerNetId);
            if (record == null || record.CancelledBeforeReservation || record.SourceBeforeSha256 != sourceBeforeSha256 ||
                record.SourceProfileId != sourceProfileId || record.SourcePath != sourcePath || !record.SourceIsMultiplayer ||
                record.SourceHostNetId != RunManager.Instance.NetService.NetId ||
                record.CommitReceipt != null || record.AbortWrittenSha256 == null)
                return false;
            string confirmed = record.ProgressConfirmedSha256 ?? record.AbortWrittenSha256;
            return evidence.ProfileId == sourceProfileId && evidence.RelativePath == sourcePath && evidence.Sha256 == confirmed &&
                NoteRunReceipt.GetRunId(evidence.Run) == sourceRun &&
                evidence.Run.Players.Any(player => player.NetId == ownerNetId) &&
                NoteRunReceipt.SavedToken(evidence.Run, transactionId) == null;
        });
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.SetUpSavedSingleplayer))]
    private static class GuardSingleplayerLoad
    {
        private static void Prefix(RunState state, SerializableRun save, out LoadScope __state)
        {
            NoteSlotStore.SourceLoadGuard guard = GuardLoadedSource(save, state, 1, multiplayer: false,
                sourceAuthority: true, out var proof, out var hostTransactions);
            __state = new LoadScope(guard, save, state, proof, hostTransactions, sourceAuthority: true);
        }
        private static void Postfix(LoadScope __state, ref Task __result)
        {
            CurrentLoad.Value = __state.Previous;
            __result = HoldUntilLoaded(__result, __state);
        }
        private static Exception? Finalizer(Exception? __exception, LoadScope? __state)
        {
            if (__exception != null && __state != null)
            {
                CurrentLoad.Value = __state.Previous;
                __state.Dispose();
            }
            return __exception;
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.SetUpSavedMultiplayer))]
    private static class GuardMultiplayerLoad
    {
        private static void Prefix(RunState state, LoadRunLobby lobby, out LoadScope __state)
        {
            bool sourceAuthority = lobby.NetService.Type == NetGameType.Host;
            NoteSlotStore.SourceLoadGuard guard = GuardLoadedSource(lobby.Run, state, lobby.NetService.NetId,
                multiplayer: true, sourceAuthority, out var proof, out var hostTransactions);
            __state = new LoadScope(guard, lobby.Run, state, proof, hostTransactions, sourceAuthority);
        }
        private static void Postfix(LoadScope __state, ref Task __result)
        {
            CurrentLoad.Value = __state.Previous;
            __result = HoldUntilLoaded(__result, __state);
        }
        private static Exception? Finalizer(Exception? __exception, LoadScope? __state)
        {
            if (__exception != null && __state != null)
            {
                CurrentLoad.Value = __state.Previous;
                __state.Dispose();
            }
            return __exception;
        }
    }
}

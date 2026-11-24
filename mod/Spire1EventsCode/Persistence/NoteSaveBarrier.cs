using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace Spire1Events.Persistence;

/// <summary>
/// Do not serialize a run between granting the old card and finishing the exchange. A ready
/// transaction remains blocked until the note room has fully exited, so the persisted snapshot
/// resumes beyond the event rather than rerolling a partially completed event.
/// </summary>
internal static class NoteSaveBarrier
{
    private static readonly Dictionary<Guid, bool> Active = new();
    private static readonly Dictionary<Guid, NoteChoiceCodec.ParticipantGuard> Participants = new();
    private static readonly HashSet<Guid> Ready = new();
    private static Task? _returnTask;
    private static readonly object Gate = new();
    private static bool _exchangeStarted;
    private static bool _confirmationWriteStarted;

    internal static bool NeedsWrittenEvidence
    {
        get { lock (Gate) return _exchangeStarted; }
    }

    internal static void Begin(Guid transactionId, NoteChoiceCodec.ParticipantGuard participants)
    {
        if (transactionId == Guid.Empty)
            throw new ArgumentException("A transaction ID is required.", nameof(transactionId));
        participants.RequireConnected();
        lock (Gate)
        {
            if (!Active.TryAdd(transactionId, false))
                throw new InvalidOperationException("The note transaction is already active.");
            Participants.Add(transactionId, participants);
            _exchangeStarted = true;
        }
        _ = TaskHelper.RunSafely(ReturnOnDisconnect(transactionId, participants));
    }

    internal static void CancelBeforeReservation(Guid transactionId)
    {
        lock (Gate)
        {
            if (!Active.TryGetValue(transactionId, out bool ready) || ready)
                throw new InvalidOperationException("The note transaction cannot be cancelled before reservation.");
            Active.Remove(transactionId);
            if (Participants.Remove(transactionId, out var participants))
                participants.Dispose();
        }
    }

    internal static void MarkReady(Guid transactionId)
    {
        lock (Gate)
        {
            if (!Active.ContainsKey(transactionId))
                throw new InvalidOperationException("The note transaction is not active.");
            Participants[transactionId].RequireConnected();
            Active[transactionId] = true;
            Ready.Add(transactionId);
        }
    }

    internal static void CheckSaveAllowed()
    {
        lock (Gate)
        {
            if (Active.Count != 0)
                throw new InvalidOperationException("A note exchange is still in progress; the run was not saved.");
            foreach (var participants in Participants.Values)
                participants.RequireConnected();
        }
    }

    internal static bool HasUnresolvedTransactions
    {
        get { lock (Gate) return Active.Count != 0 || Participants.Count != 0; }
    }

    internal static void BeginConfirmationWrite()
    {
        lock (Gate)
        {
            if (Participants.Count == 0)
                return;
            if (_confirmationWriteStarted)
                throw new InvalidOperationException("The previous note source write has not been confirmed.");
            _confirmationWriteStarted = true;
        }
    }

    private static async Task ReturnOnDisconnect(Guid transactionId, NoteChoiceCodec.ParticipantGuard participants)
    {
        await participants.Failure;
        lock (Gate)
        {
            if (!Participants.TryGetValue(transactionId, out var current) || !ReferenceEquals(current, participants))
                return;
        }
        await ReturnToMenu("A participant disconnected during the note exchange.");
    }

    internal static Task ReturnToMenu(string reason)
    {
        lock (Gate)
        {
            if (_returnTask != null)
                return _returnTask;
            var error = new InvalidOperationException(reason);
            NGame? game = NGame.Instance;
            _returnTask = game == null ? Task.FromException(error) : game.ReturnToMainMenuWithInternalError(error);
            return _returnTask;
        }
    }

    internal static bool Owns(Guid transactionId, NoteChoiceCodec.ParticipantGuard participants)
    {
        lock (Gate)
            return Participants.TryGetValue(transactionId, out var current) && ReferenceEquals(current, participants);
    }

    internal static bool IsReady(Guid transactionId)
    {
        lock (Gate)
            return Participants.ContainsKey(transactionId) && Ready.Contains(transactionId);
    }

    internal static void RequireConnected(Guid transactionId)
    {
        lock (Gate)
        {
            if (!Participants.TryGetValue(transactionId, out var participants) || !Ready.Contains(transactionId))
                throw new InvalidOperationException("The note transaction is not ready for confirmation.");
            participants.RequireConnected();
        }
    }

    internal static void ConfirmResolved(Guid transactionId)
    {
        lock (Gate)
        {
            Ready.Remove(transactionId);
            if (Participants.Remove(transactionId, out var participants))
                participants.Dispose();
        }
    }

    internal static void RequireWrittenParticipants(NotePrimaryEvidence evidence, bool multiplayer)
    {
        lock (Gate)
            foreach (var pair in Participants)
            {
                pair.Value.RequireConnected();
                if (!NoteRunReceipt.Contains(evidence.Run, pair.Key) ||
                    !NoteRecovery.HasCommittedWritten(pair.Key, evidence, multiplayer))
                    throw new InvalidOperationException("The saved run lacks a durable finished note exchange.");
            }
    }

    internal static void ConfirmWritten(SerializableRun saved)
    {
        lock (Gate)
        {
            foreach (var pair in Participants)
                if (NoteRunReceipt.Contains(saved, pair.Key))
                    pair.Value.Dispose();
            Participants.Clear();
            Ready.Clear();
            _confirmationWriteStarted = false;
        }
    }

    private static async Task ReleaseAfterExit(Task exit, EventRoom room)
    {
        await exit;
        if (room.CanonicalEvent.Id.Entry != "SPIRE1-NOTE_FOR_YOURSELF")
            return;
        lock (Gate)
        {
            foreach (bool ready in Active.Values)
                if (!ready)
                    throw new InvalidOperationException("A note exchange did not finish before the room exited.");
            foreach (var participants in Participants.Values)
                participants.RequireConnected();
            Active.Clear();
        }
    }

    [HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.SaveRun), new Type[] { typeof(AbstractRoom) })]
    private static class BlockLiveRunSave
    {
        private static void Prefix() => CheckSaveAllowed();
    }

    [HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.SaveRun), new Type[] { typeof(SerializableRun), typeof(bool) })]
    private static class BlockSnapshotSave
    {
        private static void Prefix() => CheckSaveAllowed();
    }

    [HarmonyPatch(typeof(EventRoom), nameof(EventRoom.Exit))]
    private static class ReleaseWhenRoomExits
    {
        private static void Postfix(EventRoom __instance, ref Task __result) =>
            __result = ReleaseAfterExit(__result, __instance);
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.CleanUp))]
    private static class ClearDiscardedRun
    {
        private static Exception? Finalizer(RunManager __instance, Exception? __exception)
        {
            if (__instance.State == null)
            {
                lock (Gate)
                {
                    Active.Clear();
                    foreach (var participants in Participants.Values)
                        participants.Dispose();
                    Participants.Clear();
                    Ready.Clear();
                    _returnTask = null;
                    _confirmationWriteStarted = false;
                    _exchangeStarted = false;
                }
            }
            return __exception;
        }
    }
}

/// <summary>Publishes a primary-file snapshot only after the matching host Saved event and write task.</summary>
internal static class NoteSavedSnapshot
{
    private sealed class Attempt
    {
        internal required RunSaveManager Manager;
        internal required ISaveStore Store;
        internal required IProfileIdProvider Profile;
        internal required int ProfileId;
        internal required string Path;
        internal required SerializableRun Save;
        internal required bool Multiplayer;
        internal Attempt? Previous;
        internal bool Contended;
        internal bool ProtectedReload;
        internal NoteSlotStore.SourceLoadGuard? WriteGuard;
        internal IReadOnlyList<Guid> Progress = Array.Empty<Guid>();
        internal int SawSaved;
        internal bool Attached;

        internal void OnSaved()
        {
            if (ReferenceEquals(Current.Value, this))
                Interlocked.Exchange(ref SawSaved, 1);
        }
    }

    private sealed class SaveCall
    {
        internal SaveCall? Previous;
        internal NoteRecovery.ForeignSourcePendingException? Blocked;
    }

    private sealed class ExternalWrite
    {
        internal required ISaveStore Store;
        internal required string Path;
    }

    private static readonly AsyncLocal<Attempt?> Current = new();
    private static readonly AsyncLocal<SaveCall?> CurrentSaveCall = new();
    private static readonly object Gate = new();
    private static readonly List<Attempt> ActiveWrites = new();
    private static readonly List<ExternalWrite> ActiveExternalWrites = new();
    internal static event Action<NotePrimaryEvidence, bool>? Written;

    /// <summary>Reads only the current primary file, without migration or backup recovery.</summary>
    internal static SerializableRun ReadCurrentPrimary(bool multiplayer) =>
        WithCurrentPrimaryEvidence(multiplayer, static evidence => evidence.Run);

    internal static T WithCurrentPrimary<T>(bool multiplayer, Func<SerializableRun, T> observe) =>
        WithCurrentPrimaryEvidence(multiplayer, evidence => observe(evidence.Run));

    internal static T WithCurrentPrimaryEvidence<T>(bool multiplayer, Func<NotePrimaryEvidence, T> observe)
    {
        SaveManager manager = SaveManager.Instance;
        int profileId = manager.CurrentProfileId;
        var field = AccessTools.Field(typeof(SaveManager), "_saveStore")
            ?? throw new InvalidOperationException("The host save store is unavailable.");
        var store = field.GetValue(manager) as ISaveStore
            ?? throw new InvalidOperationException("The host save store is unavailable.");
        string path = RunSaveManager.GetRunSavePath(profileId, multiplayer
            ? RunSaveManager.multiplayerRunSaveFileName : RunSaveManager.runSaveFileName);
        lock (Gate)
        {
            foreach (Attempt active in ActiveWrites)
                if (ReferenceEquals(active.Store, store) && active.Path == path)
                    throw new InvalidOperationException("The source run is currently being written.");
            foreach (ExternalWrite active in ActiveExternalWrites)
                if (ReferenceEquals(active.Store, store) && active.Path == path)
                    throw new InvalidOperationException("The source run is being synchronized or cleaned up.");
            NotePrimaryEvidence evidence = ReadPrimary(store, path, profileId);
            if (manager.CurrentProfileId != profileId)
                throw new InvalidDataException("The source profile changed while its saved run was read.");
            return observe(evidence);
        }
    }

    internal static T WithLoadedSourceEvidence<T>(NoteLoadProvenance.Proof proof, NoteReloadCheckpoint? checkpoint,
        bool preserveTemporary, Func<NotePrimaryEvidence, T> observe)
    {
        SaveManager manager = SaveManager.Instance;
        ISaveStore store = AccessTools.Field(typeof(SaveManager), "_saveStore")?.GetValue(manager) as ISaveStore
            ?? throw new InvalidOperationException("The host save store is unavailable.");
        if (!ReferenceEquals(store, proof.Store) || manager.CurrentProfileId != proof.ProfileId)
            throw new InvalidOperationException("The loaded note source belongs to another save store or profile.");
        lock (Gate)
        {
            foreach (Attempt active in ActiveWrites)
                if (ReferenceEquals(active.Store, store) && active.Path == proof.Path)
                    throw new InvalidOperationException("The source run is currently being written.");
            foreach (ExternalWrite active in ActiveExternalWrites)
                if (ReferenceEquals(active.Store, store) && active.Path == proof.Path)
                    throw new InvalidOperationException("The source run is being synchronized or cleaned up.");
            if (proof.ParsedPath == proof.Path)
                return observe(ReadPrimary(store, proof.Path, proof.ProfileId));
            if (proof.ParsedPath != proof.Path + ".backup" || checkpoint is not { } intent ||
                intent.Path != proof.Path || intent.ProfileId != proof.ProfileId ||
                intent.InputSha256 != proof.Sha256 ||
                (intent.RunFingerprint != proof.RunFingerprint && intent.RunFingerprint != proof.SourceFingerprint))
                throw new InvalidOperationException("The loaded backup does not match a durable note reload intent.");
            string physical = PhysicalPath(store, proof.Path);
            if (FileExists(physical))
                throw new InvalidOperationException("The primary run appeared after the backup was loaded.");
            string temporary = physical + ".tmp";
            string retainedExpected = RetainedPath(physical, intent.TransactionId, intent.OutputSha256);
            string? temporarySha = FileExists(temporary) ? HashFile(temporary) : null;
            if (temporarySha != intent.OutputSha256 &&
                (!FileExists(retainedExpected) || HashFile(retainedExpected) != intent.OutputSha256))
                throw new InvalidOperationException("The interrupted reload output has no matching retained bytes.");
            if (preserveTemporary && temporarySha != null)
                RetainTemporary(temporary, RetainedPath(physical, intent.TransactionId, temporarySha), temporarySha);
            NotePrimaryEvidence evidence = ReadPrimary(store, proof.ParsedPath, proof.ProfileId);
            if (evidence.Sha256 != proof.Sha256 || !proof.MatchesSource(evidence.Run))
                throw new InvalidOperationException("The loaded backup changed after it was parsed.");
            return observe(evidence);
        }
    }

    private static string RetainedPath(string primary, Guid transactionId, string sha256) =>
        primary + ".note-recovery-" + transactionId.ToString("N") + "-" + sha256 + ".bin";

    private static bool FileExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void RetainTemporary(string source, string destination, string expectedSha256)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, FileOptions.SequentialScan);
        if (Convert.ToHexString(SHA256.HashData(input)) != expectedSha256)
            throw new InvalidOperationException("The interrupted reload bytes changed while being retained.");
        if (FileExists(destination))
        {
            if (HashFile(destination) != expectedSha256)
                throw new InvalidOperationException("The retained reload evidence has different bytes.");
            return;
        }
        input.Position = 0;
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32768);
        input.CopyTo(output, 32768);
        output.Flush(flushToDisk: true);
    }

    private static string PhysicalPath(ISaveStore store, string path)
    {
        string physical = store.GetFullPath(path);
        if (physical.StartsWith("user://", StringComparison.Ordinal))
            physical = Godot.ProjectSettings.GlobalizePath(physical);
        if (!Path.IsPathFullyQualified(physical))
            throw new InvalidDataException("The source run does not resolve to a physical file.");
        return physical;
    }

    private static NotePrimaryEvidence ReadPrimary(ISaveStore store, string path, int profileId)
    {
        string physical = PhysicalPath(store, path);
        using var stream = new FileStream(physical, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, FileOptions.SequentialScan);
        if (stream.Length == 0)
            throw new InvalidDataException("The saved source run is empty.");
        string sha256 = Convert.ToHexString(SHA256.HashData(stream));
        stream.Position = 0;
        SerializableRun save = JsonSerializer.Deserialize(stream, JsonSerializationUtility.GetTypeInfo<SerializableRun>())
            ?? throw new InvalidDataException("The saved source run is null.");
        return new NotePrimaryEvidence(save, sha256, profileId, path);
    }

    private static Attempt Begin(RunSaveManager manager, ISaveStore store, IProfileIdProvider profile, SerializableRun save, bool multiplayer)
    {
        int profileId = profile.CurrentProfileId;
        var attempt = new Attempt
        {
            Manager = manager,
            Store = store,
            Profile = profile,
            ProfileId = profileId,
            Path = RunSaveManager.GetRunSavePath(profileId, multiplayer
                ? RunSaveManager.multiplayerRunSaveFileName : RunSaveManager.runSaveFileName),
            Save = save,
            Multiplayer = multiplayer,
            Previous = Current.Value,
        };
        lock (Gate)
        {
            try
            {
                attempt.WriteGuard = NoteRecovery.BeginSourceWrite();
                attempt.Progress = NoteRecovery.CheckSourceWrite(save, multiplayer, attempt.WriteGuard);
                NoteSaveBarrier.BeginConfirmationWrite();
                attempt.ProtectedReload = NoteRecovery.NeedsReloadEvidence(save);
                foreach (ExternalWrite active in ActiveExternalWrites)
                    if (ReferenceEquals(active.Store, store) && active.Path == attempt.Path)
                    {
                        if (attempt.ProtectedReload || attempt.Progress.Count != 0)
                            throw new InvalidOperationException("The note source is being synchronized or cleaned up.");
                        attempt.Contended = true;
                    }
                foreach (Attempt active in ActiveWrites)
                {
                    if (!ReferenceEquals(active.Store, store) || active.Path != attempt.Path)
                        continue;
                    if (active.ProtectedReload || active.Progress.Count != 0 || attempt.ProtectedReload || attempt.Progress.Count != 0)
                        throw new InvalidOperationException("The note source is protected by another write.");
                    active.Contended = true;
                    attempt.Contended = true;
                }
                ActiveWrites.Add(attempt);
                manager.Saved += attempt.OnSaved;
                attempt.Attached = true;
                Current.Value = attempt;
            }
            catch (NoteRecovery.ForeignSourcePendingException ex)
            {
                attempt.WriteGuard?.Dispose();
                attempt.WriteGuard = null;
                if (CurrentSaveCall.Value is { } call)
                    call.Blocked = ex;
                throw;
            }
            catch
            {
                attempt.WriteGuard?.Dispose();
                attempt.WriteGuard = null;
                _ = TaskHelper.RunSafely(NoteSaveBarrier.ReturnToMenu("The note source write could not be prepared."));
                throw;
            }
        }
        return attempt;
    }

    private static void Detach(Attempt attempt)
    {
        lock (Gate)
        {
            if (attempt.Attached)
            {
                attempt.Manager.Saved -= attempt.OnSaved;
                attempt.Attached = false;
                ActiveWrites.Remove(attempt);
            }
            attempt.WriteGuard?.Dispose();
            attempt.WriteGuard = null;
        }
    }

    private static ExternalWrite? BeginExternal(ISaveStore store, string path)
    {
        string name = Path.GetFileName(path.Replace('\\', '/'));
        if (name != RunSaveManager.runSaveFileName && name != RunSaveManager.multiplayerRunSaveFileName)
            return null;
        NoteSaveBarrier.CheckSaveAllowed();
        var external = new ExternalWrite { Store = store, Path = path };
        lock (Gate)
        {
            foreach (Attempt active in ActiveWrites)
            {
                if (!ReferenceEquals(active.Store, store) || active.Path != path)
                    continue;
                if (active.ProtectedReload || active.Progress.Count != 0)
                    throw new InvalidOperationException("The source run is protected during note recovery.");
                active.Contended = true;
            }
            ActiveExternalWrites.Add(external);
        }
        return external;
    }

    private static void EndExternal(ExternalWrite? external)
    {
        if (external == null)
            return;
        lock (Gate)
            ActiveExternalWrites.Remove(external);
    }

    private static async Task ObserveExternal(Task operation, ExternalWrite? external)
    {
        try { await operation; }
        finally { EndExternal(external); }
    }

    [HarmonyPatch(typeof(CloudSaveStore), nameof(CloudSaveStore.SyncCloudToLocal))]
    private static class ObserveCloudDownload
    {
        private static void Prefix(CloudSaveStore __instance, string path, out ExternalWrite? __state) =>
            __state = BeginExternal(__instance, path);
        private static void Postfix(ExternalWrite? __state, ref Task __result) =>
            __result = ObserveExternal(__result, __state);
        private static Exception? Finalizer(Exception? __exception, ExternalWrite? __state)
        {
            if (__exception != null) EndExternal(__state);
            return __exception;
        }
    }

    [HarmonyPatch(typeof(SaveManager), "CleanupStaleCurrentRunSaveForProfile")]
    private static class ObserveStaleCleanup
    {
        private static void Prefix(ISaveStore ____saveStore, int profileId, string runSaveFileName, out ExternalWrite? __state) =>
            __state = BeginExternal(____saveStore, RunSaveManager.GetRunSavePath(profileId, runSaveFileName));
        private static Exception? Finalizer(Exception? __exception, ExternalWrite? __state)
        {
            EndExternal(__state);
            return __exception;
        }
    }

    private static async Task Observe(Task write, Attempt attempt)
    {
        try
        {
            await write;
            if (!NoteRunIdentity.NeedsWrittenEvidence && !NoteSaveBarrier.NeedsWrittenEvidence &&
                !NoteRecovery.NeedsReloadEvidence(attempt.Save) && attempt.Progress.Count == 0)
                return;
            lock (Gate)
            {
                if (attempt.Contended || Volatile.Read(ref attempt.SawSaved) != 1 ||
                    attempt.Profile.CurrentProfileId != attempt.ProfileId)
                {
                    if (NoteSaveBarrier.HasUnresolvedTransactions || NoteRecovery.NeedsReloadEvidence(attempt.Save) || attempt.Progress.Count != 0)
                        throw new InvalidOperationException("The saved note source could not be tied to this write.");
                    return;
                }
                NotePrimaryEvidence evidence = ReadPrimary(attempt.Store, attempt.Path, attempt.ProfileId);
                NoteRecovery.RecordHostWritten(evidence, attempt.Multiplayer, attempt.WriteGuard, attempt.Progress);
                NoteRecovery.RecordReloadWritten(attempt.Save, evidence);
                attempt.WriteGuard?.Dispose();
                attempt.WriteGuard = null;
                SerializableRun persisted = evidence.Run;
                NoteSaveBarrier.RequireWrittenParticipants(evidence, attempt.Multiplayer);
                Written?.Invoke(evidence, attempt.Multiplayer);
                NoteSaveBarrier.ConfirmWritten(persisted);
            }
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"Could not verify the saved note source snapshot: {ex}");
            if (NoteSaveBarrier.HasUnresolvedTransactions || attempt.ProtectedReload || attempt.Progress.Count != 0)
                _ = TaskHelper.RunSafely(NoteSaveBarrier.ReturnToMenu("The note source could not be confirmed."));
            throw;
        }
        finally
        {
            Detach(attempt);
        }
    }

    private static async Task PropagateBlockedSave(Task operation, SaveCall call)
    {
        await operation;
        if (call.Blocked != null)
            ExceptionDispatchInfo.Capture(call.Blocked).Throw();
    }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SaveRun))]
    private static class ExposeBlockedSave
    {
        private static void Prefix(out SaveCall __state)
        {
            __state = new SaveCall { Previous = CurrentSaveCall.Value };
            CurrentSaveCall.Value = __state;
        }

        private static void Postfix(SaveCall __state, ref Task __result)
        {
            CurrentSaveCall.Value = __state.Previous;
            __result = PropagateBlockedSave(__result, __state);
        }

        private static Exception? Finalizer(Exception? __exception, SaveCall? __state)
        {
            if (__exception != null && __state != null)
                CurrentSaveCall.Value = __state.Previous;
            return __exception;
        }
    }

    [HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.SaveRun), new Type[] { typeof(SerializableRun), typeof(bool) })]
    private static class ObserveSnapshotSave
    {
        private static void Prefix(RunSaveManager __instance, SerializableRun save, bool isMultiplayer,
            ISaveStore ____saveStore, IProfileIdProvider ____profileIdProvider, out Attempt __state) =>
            __state = Begin(__instance, ____saveStore, ____profileIdProvider, save, isMultiplayer);

        private static void Postfix(Attempt __state, ref Task __result)
        {
            Current.Value = __state.Previous;
            __result = Observe(__result, __state);
        }

        private static Exception? Finalizer(Exception? __exception, Attempt? __state)
        {
            if (__exception != null && __state != null)
            {
                Current.Value = __state.Previous;
                Detach(__state);
            }
            return __exception;
        }
    }
}

internal readonly record struct NotePrimaryEvidence(SerializableRun Run, string Sha256, int ProfileId, string RelativePath);

internal readonly record struct NoteReloadCheckpoint(Guid TransactionId, int ProfileId, string Path,
    string InputSha256, string OutputSha256, string RunFingerprint);

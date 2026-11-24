using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using BaseLib.Patches.Saves;
using HarmonyLib;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using MegaCrit.Sts2.Core.Saves.Migrations;
using MegaCrit.Sts2.Core.Saves.Runs;
using Spire1Events.Config;

namespace Spire1Events.Persistence;

/// <summary>Associates a save object with the exact primary bytes parsed by the host loader.</summary>
internal static class NoteLoadProvenance
{
    internal sealed class Proof
    {
        internal required ISaveStore Store;
        internal required int ProfileId;
        internal required string Path;
        internal required string ParsedPath;
        internal required string Sha256;
        internal required bool Multiplayer;
        internal required Guid? RunId;
        internal required int NumReloads;
        internal required Dictionary<ulong, string> Decks;
        internal required string RunFingerprint;
        internal required string SourceFingerprint;

        internal bool Matches(SerializableRun run) => MatchesFingerprint(run, RunFingerprint);

        internal bool MatchesSource(SerializableRun run) => MatchesFingerprint(run, SourceFingerprint);

        private bool MatchesFingerprint(SerializableRun run, string fingerprint)
        {
            if (NoteRunReceipt.GetRunId(run) != RunId || run.Players.Count != Decks.Count ||
                !string.Equals(fingerprint, FingerprintSave(run), StringComparison.Ordinal))
                return false;
            foreach (var player in run.Players)
                if (!Decks.TryGetValue(player.NetId, out string? expected) ||
                    !string.Equals(expected, NoteRunReceipt.DeckHash(player.Deck), StringComparison.Ordinal))
                    return false;
            return true;
        }

        internal Proof ForCanonicalized(SerializableRun save) => new()
        {
            Store = Store,
            ProfileId = ProfileId,
            Path = Path,
            ParsedPath = ParsedPath,
            Sha256 = Sha256,
            Multiplayer = Multiplayer,
            RunId = RunId,
            NumReloads = NumReloads,
            Decks = Decks,
            SourceFingerprint = SourceFingerprint,
            RunFingerprint = FingerprintSave(save)
        };

        internal bool Matches(IRunState run, SerializableRun source)
        {
            return run is RunState state && StateBindings.TryGetValue(run, out StateBinding? binding) &&
                ReferenceEquals(binding.Source, source) && ReferenceEquals(binding.Proof, this) &&
                NoteRunReceipt.GetRunId(run) == RunId &&
                string.Equals(binding.Fingerprint, FingerprintState(state), StringComparison.Ordinal);
        }
    }

    private sealed class ReadScope
    {
        internal required ISaveStore Store;
        internal required int ProfileId;
        internal required string Path;
        internal required bool Multiplayer;
        internal ReadScope? Previous;
        internal SerializableRun? Parsed;
        internal string? Sha256;
        internal string? ParsedPath;
    }

    private sealed class ParseAttempt
    {
        internal required ReadScope Scope;
        internal required string Sha256;
        internal required string ParsedPath;
    }

    private sealed class StateBinding
    {
        internal required SerializableRun Source;
        internal required Proof Proof;
        internal required string Fingerprint;
    }

    private static readonly AsyncLocal<ReadScope?> Current = new();
    private static readonly ConditionalWeakTable<SerializableRun, Proof> Proofs = new();
    private static readonly ConditionalWeakTable<IRunState, StateBinding> StateBindings = new();

    internal static Proof? For(SerializableRun save) => Proofs.TryGetValue(save, out Proof? proof) ? proof : null;

    internal static string FingerprintSource(SerializableRun save) => FingerprintSave(save);

    internal static bool MatchesLiveState(SerializableRun save, IRunState run) =>
        run is RunState state && FingerprintSourceProjection(save) == FingerprintState(state);

    private static string FingerprintSave(SerializableRun save, bool omitCustomGame = false)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(save, JsonSerializationUtility.GetTypeInfo<SerializableRun>());
        JsonObject root = JsonNode.Parse(bytes)?.AsObject()
            ?? throw new InvalidDataException("The source run did not serialize to an object.");
        root.Remove("save_time");
        root.Remove("num_reloads");
        if (omitCustomGame)
            root.Remove("is_custom_game");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToJsonString())));
    }

    private static string FingerprintState(RunState run)
    {
        var snapshot = new SerializableRun
        {
            Acts = run.Acts.Select(act => act.ToSave()).ToList(),
            Modifiers = run.Modifiers.Select(modifier => modifier.ToSerializable()).ToList(),
            CurrentActIndex = run.CurrentActIndex,
            EventsSeen = run.VisitedEventIds.ToList(),
            GameMode = run.GameMode,
            IsCustomGame = run.IsCustomGame,
            SerializableOdds = run.Odds.ToSerializable(),
            SerializableSharedRelicGrabBag = run.SharedRelicGrabBag.ToSerializable(),
            Players = run.Players.Select(player => player.ToSerializable()).ToList(),
            SerializableRng = run.Rng.ToSerializable(),
            VisitedMapCoords = run.VisitedMapCoords.ToList(),
            MapPointHistory = run.MapPointHistory.Select(history => history.ToList()).ToList(),
            Ascension = run.AscensionLevel,
            ExtraFields = run.ExtraFields.ToSerializable()
        };
        // The live run intentionally omits EventRunSnapshot. Reconstitute its actual bound
        // options in this private projection, exactly as the production ToSave postfix does.
        EventRunSettings.Attach(snapshot, EventRunSettings.ForRunSettings(run));
        ExtendedSaveHandlers<IRunState, SerializableRun>.ExtendedData[snapshot] =
            new ExtendedSaveHandlers<IRunState, SerializableRun>.ExtendedSaveData(run);
        return FingerprintSave(snapshot);
    }

    private static string FingerprintSourceProjection(SerializableRun save)
    {
        var snapshot = new SerializableRun
        {
            Acts = save.Acts.Select(act => new SerializableActModel { Id = act.Id, SerializableRooms = act.SerializableRooms }).ToList(),
            Modifiers = save.Modifiers.ToList(),
            CurrentActIndex = save.CurrentActIndex,
            EventsSeen = save.EventsSeen,
            GameMode = save.GameMode,
            IsCustomGame = save.IsCustomGame,
            SerializableOdds = save.SerializableOdds,
            SerializableSharedRelicGrabBag = save.SerializableSharedRelicGrabBag,
            Players = save.Players,
            SerializableRng = save.SerializableRng,
            VisitedMapCoords = save.VisitedMapCoords,
            MapPointHistory = save.MapPointHistory,
            Ascension = save.Ascension,
            ExtraFields = save.ExtraFields
        };
        // Normalize only our unique marker (or the documented defaults for legacy saves).
        // Attach mutates the list, so never alias or modify the loader's original modifiers.
        EventRunSettings.Attach(snapshot, EventRunSettings.FromSave(save));
        ExtendedSaveHandlers<IRunState, SerializableRun>.ExtendedData[snapshot] =
            ExtendedSaveHandlers<IRunState, SerializableRun>.ExtendedData[save];
        return FingerprintSave(snapshot);
    }

    private static ReadScope Begin(ISaveStore store, IProfileIdProvider profile, bool multiplayer)
    {
        int profileId = profile.CurrentProfileId;
        var scope = new ReadScope
        {
            Store = store,
            ProfileId = profileId,
            Path = RunSaveManager.GetRunSavePath(profileId, multiplayer
                ? RunSaveManager.multiplayerRunSaveFileName : RunSaveManager.runSaveFileName),
            Multiplayer = multiplayer,
            Previous = Current.Value
        };
        Current.Value = scope;
        return scope;
    }

    private static void Finish(ReadScope scope, ReadSaveResult<SerializableRun> result)
    {
        Current.Value = scope.Previous;
        if (result.Status != ReadSaveStatus.Success || result.SaveData == null ||
            !ReferenceEquals(result.SaveData, scope.Parsed) || scope.Sha256 == null || scope.ParsedPath == null ||
            SaveManager.Instance.CurrentProfileId != scope.ProfileId)
            return;
        try
        {
            var decks = result.SaveData.Players.ToDictionary(player => player.NetId,
                player => NoteRunReceipt.DeckHash(player.Deck));
            var proof = new Proof
            {
                Store = scope.Store,
                ProfileId = scope.ProfileId,
                Path = scope.Path,
                ParsedPath = scope.ParsedPath,
                Sha256 = scope.Sha256,
                Multiplayer = scope.Multiplayer,
                RunId = NoteRunReceipt.GetRunId(result.SaveData),
                NumReloads = result.SaveData.NumReloads,
                RunFingerprint = FingerprintSave(result.SaveData),
                SourceFingerprint = FingerprintSave(result.SaveData),
                Decks = decks
            };
            Proofs.Add(result.SaveData, proof);
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"Could not bind note source provenance: {ex}");
        }
    }

    private static ParseAttempt? BeginParse(ISaveStore store, string filePath, string content)
    {
        ReadScope? scope = Current.Value;
        if (scope == null || !ReferenceEquals(scope.Store, store) ||
            (filePath != scope.Path && filePath != scope.Path + ".backup"))
            return null;
        try
        {
            string physical = store.GetFullPath(filePath);
            if (physical.StartsWith("user://", StringComparison.Ordinal))
                physical = Godot.ProjectSettings.GlobalizePath(physical);
            if (!System.IO.Path.IsPathFullyQualified(physical))
                return null;
            using var stream = new FileStream(physical, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, FileOptions.SequentialScan);
            if (stream.Length == 0)
                return null;
            string sha256 = Convert.ToHexString(SHA256.HashData(stream));
            stream.Position = 0;
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true), false, 32768, leaveOpen: false);
            if (!string.Equals(reader.ReadToEnd(), content, StringComparison.Ordinal))
                return null;
            return new ParseAttempt { Scope = scope, Sha256 = sha256, ParsedPath = filePath };
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"Could not bind the parsed note source bytes: {ex}");
            return null;
        }
    }

    [HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.LoadRunSave))]
    private static class CaptureSingleplayer
    {
        private static void Prefix(ISaveStore ____saveStore, IProfileIdProvider ____profileIdProvider, out ReadScope __state) =>
            __state = Begin(____saveStore, ____profileIdProvider, false);
        private static void Postfix(ReadScope __state, ReadSaveResult<SerializableRun> __result) => Finish(__state, __result);
        private static Exception? Finalizer(Exception? __exception, ReadScope? __state)
        {
            if (__exception != null && __state != null) Current.Value = __state.Previous;
            return __exception;
        }
    }

    [HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.LoadMultiplayerRunSave))]
    private static class CaptureMultiplayer
    {
        private static void Prefix(ISaveStore ____saveStore, IProfileIdProvider ____profileIdProvider, out ReadScope __state) =>
            __state = Begin(____saveStore, ____profileIdProvider, true);
        private static void Postfix(ReadScope __state, ReadSaveResult<SerializableRun> __result) => Finish(__state, __result);
        private static Exception? Finalizer(Exception? __exception, ReadScope? __state)
        {
            if (__exception != null && __state != null) Current.Value = __state.Previous;
            return __exception;
        }
    }

    [HarmonyPatch]
    private static class CaptureActualParse
    {
        private static MethodBase TargetMethod() => AccessTools.Method(typeof(MigrationManager), "LoadWithAggressiveRecovery")
            .MakeGenericMethod(typeof(SerializableRun));
        private static void Prefix(ISaveStore ____saveStore, string filePath, string content, out ParseAttempt? __state) =>
            __state = BeginParse(____saveStore, filePath, content);
        private static void Postfix(ParseAttempt? __state, ReadSaveResult<SerializableRun> __result)
        {
            if (__state != null && __result.Status == ReadSaveStatus.Success && __result.SaveData != null)
            {
                __state.Scope.Parsed = __result.SaveData;
                __state.Scope.Sha256 = __state.Sha256;
                __state.Scope.ParsedPath = __state.ParsedPath;
            }
        }
    }

    [HarmonyPatch(typeof(RunState), nameof(RunState.FromSerializable))]
    [HarmonyAfter("BaseLib")]
    private static class BindRestoredState
    {
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(SerializableRun save, RunState __result)
        {
            try
            {
                Proof? proof = For(save);
                if (proof == null || !proof.Matches(save))
                    return;
                string restored = FingerprintState(__result);
                if (restored != FingerprintSourceProjection(save))
                    return;
                StateBindings.Add(__result, new StateBinding
                {
                    Source = save,
                    Proof = proof,
                    Fingerprint = restored
                });
            }
            catch (Exception ex)
            {
                MainFile.Logger.Error($"Could not bind the restored note run state: {ex}");
            }
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.CanonicalizeSave))]
    [HarmonyAfter("BaseLib")]
    private static class PropagateCanonicalized
    {
        private static void Prefix(SerializableRun save, out Proof? __state) => __state = For(save);
        private static void Postfix(SerializableRun save, SerializableRun __result, Proof? __state)
        {
            if (__state == null)
                return;
            try
            {
                bool same = FingerprintSave(save) == FingerprintSave(__result);
                bool customModeNormalization = save.IsCustomGame && !__result.IsCustomGame &&
                    FingerprintSave(save, omitCustomGame: true) == FingerprintSave(__result, omitCustomGame: true);
                if (__state.Matches(save) && (same || customModeNormalization) &&
                    NoteRunReceipt.GetRunId(__result) == __state.RunId)
                    Proofs.Add(__result, __state.ForCanonicalized(__result));
            }
            catch (Exception ex)
            {
                MainFile.Logger.Error($"Could not carry note source provenance through canonicalization: {ex}");
            }
        }
    }
}

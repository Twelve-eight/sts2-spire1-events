using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Spire1Events.Persistence;

/// <summary>
/// A host-generated run identity is shared before room entry and saved alongside the run. It is
/// transaction evidence only; slot storage remains one file per local profile in every game mode.
/// </summary>
internal static class NoteRunIdentity
{
    private static Task? _ready;
    private static IRunState? _run;
    private static IRunState? _recoveryAttempted;
    private static Guid? _lastWrittenRun;
    private sealed class NewRunMarker { }
    private static readonly ConditionalWeakTable<IRunState, NewRunMarker> NewRuns = new();
    private static bool _initialized;

    internal static void Initialize()
    {
        if (_initialized)
            return;
        NoteSavedSnapshot.Written += OnSnapshotWritten;
        _initialized = true;
    }

    internal static Player HostPlayer(IRunState run)
    {
        var service = RunManager.Instance.NetService;
        ulong hostId = service.Type switch
        {
            NetGameType.Singleplayer or NetGameType.Host => service.NetId,
            NetGameType.Client => (service as INetClientGameService)?.NetClient?.HostNetId
                ?? throw new InvalidOperationException("The note exchange cannot identify the host."),
            _ => throw new InvalidOperationException("The note exchange is unavailable for this network session.")
        };
        return run.GetPlayer(hostId) ?? throw new InvalidOperationException("The note exchange host is not in the run.");
    }

    internal static Guid RequireCurrent(IRunState run)
    {
        if (!ReferenceEquals(_run, run) || _ready == null || !_ready.IsCompletedSuccessfully)
            throw new InvalidOperationException("The note source run identity has not synchronized.");
        return NoteRunReceipt.GetRunId(run) ?? throw new InvalidOperationException("The note source run identity is absent.");
    }

    internal static bool IsKnownSaved(IRunState run) => _lastWrittenRun == RequireCurrent(run);

    internal static bool NeedsWrittenEvidence
    {
        get
        {
            if (_run == null || _ready == null || !_ready.IsCompletedSuccessfully)
                return false;
            Guid? id = NoteRunReceipt.GetRunId(_run);
            return id.HasValue && _lastWrittenRun != id;
        }
    }

    private static void OnSnapshotWritten(NotePrimaryEvidence evidence, bool multiplayer)
    {
        Guid? id = NoteRunReceipt.GetRunId(evidence.Run);
        if (id.HasValue)
            _lastWrittenRun = id;
    }

    private static void Start(IRunState run)
    {
        _run = run;
        var manager = RunManager.Instance;
        var service = manager.NetService;
        if (service.Type is NetGameType.None or NetGameType.Replay)
        {
            _ready = Task.CompletedTask;
            return;
        }
        if (service.Type == NetGameType.Singleplayer)
        {
            if (!NoteRunReceipt.GetRunId(run).HasValue)
            {
                if (!NewRuns.TryGetValue(run, out _))
                    NoteRecovery.RequireLegacyIdentitySafe(multiplayer: false);
                NoteRunReceipt.SetRunId(run, Guid.NewGuid());
            }
            _ready = Task.CompletedTask;
            return;
        }
        Player host = HostPlayer(run);
        uint[] choices = NoteChoiceCodec.Reserve(manager.PlayerChoiceSynchronizer, host);
        if (service.Type == NetGameType.Host)
        {
            Guid? existing = NoteRunReceipt.GetRunId(run);
            if (!existing.HasValue && !NewRuns.TryGetValue(run, out _))
                NoteRecovery.RequireLegacyIdentitySafe(multiplayer: true);
            Guid id = existing ?? Guid.NewGuid();
            NoteRunReceipt.SetRunId(run, id);
            NoteChoiceCodec.Send(manager.PlayerChoiceSynchronizer, host, choices, id.ToString("N"));
            _ready = Task.CompletedTask;
        }
        else
        {
            _ready = ReceiveHostIdentity(run, host, choices);
        }
    }

    private static async Task ReceiveHostIdentity(IRunState run, Player host, uint[] choices)
    {
        string? value = await NoteChoiceCodec.ReceiveIdentity(RunManager.Instance.PlayerChoiceSynchronizer, host, choices);
        if (!Guid.TryParseExact(value, "N", out Guid id) || id == Guid.Empty || value != id.ToString("N"))
            throw new InvalidDataException("The note source run identity is malformed.");
        NoteRunReceipt.SetRunId(run, id);
    }

    private static async Task AwaitIdentity(Task original)
    {
        await original;
        if (_run == null)
            return;
        if (_ready == null)
            throw new InvalidOperationException("The note source run identity was not initialized.");
        await _ready;
        if (!ReferenceEquals(_recoveryAttempted, _run))
        {
            _recoveryAttempted = _run;
            NoteRecovery.TryRecoverForRun(_run);
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.Launch))]
    private static class StartRun
    {
        private static void Postfix(RunState __result) => Start(__result);
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.SetUpNewSingleplayer))]
    private static class RememberNewSingleplayer
    {
        private static void Postfix(RunState state) => NewRuns.GetValue(state, static _ => new NewRunMarker());
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.SetUpNewMultiplayer))]
    private static class RememberNewMultiplayer
    {
        private static void Postfix(RunState state) => NewRuns.GetValue(state, static _ => new NewRunMarker());
    }

    [HarmonyPatch(typeof(CombatStateSynchronizer), nameof(CombatStateSynchronizer.WaitForSync))]
    private static class WaitBeforeRoom
    {
        private static void Postfix(ref Task __result) => __result = AwaitIdentity(__result);
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.CleanUp))]
    private static class ClearRun
    {
        private static Exception? Finalizer(RunManager __instance, Exception? __exception)
        {
            if (__instance.State == null)
            {
                _run = null;
                _ready = null;
                _recoveryAttempted = null;
            }
            return __exception;
        }
    }
}

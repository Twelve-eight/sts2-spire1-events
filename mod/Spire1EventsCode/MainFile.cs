using System.Reflection;
using BaseLib.Config;
using BaseLib.Patches.Localization;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;
using Spire1Events.Config;
using Spire1Events.Persistence;

namespace Spire1Events;

[ModInitializer(nameof(Initialize))]
public partial class MainFile : Node
{
    public const string ModId = "Spire1Events";

    public static MegaCrit.Sts2.Core.Logging.Logger Logger { get; } =
        new(ModId, MegaCrit.Sts2.Core.Logging.LogType.Generic);

    public static void Initialize()
    {
        // Register the run extension before any initialization can create run JSON metadata.
        NoteRunReceipt.Initialize();
        Spire1Events.Events.AddictBagRunState.Initialize();
        SimpleLoc.EnableSimpleLoc(ModId);
        ModConfigRegistry.Register(ModId, new EventsConfig());
        var harmony = new Harmony(ModId);
        Godot.Bridge.ScriptManagerBridge.LookupScriptsInAssembly(Assembly.GetExecutingAssembly());
        harmony.PatchAll(typeof(MainFile).Assembly);
    }
}

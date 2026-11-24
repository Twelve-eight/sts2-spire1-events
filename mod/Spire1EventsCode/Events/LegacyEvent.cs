using BaseLib.Abstracts;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Acts;

namespace Spire1Events.Events;

public abstract class LegacyEvent : CustomEventModel
{
    private static ActModel[]? _act1;
    private static ActModel[]? _act2;
    private static ActModel[]? _act3;
    private string? _portraitPath;

    protected LegacyEvent() { }
    protected LegacyEvent(bool autoAdd) : base(autoAdd) { }

    protected virtual string? PortraitFile => null;

    public override string? CustomInitialPortraitPath => PortraitFile is { } file
        ? _portraitPath ??= EventArt.PortraitPath(file)
        : null;

    // These initial non-empty arrays let BaseLib classify act events during model construction.
    // Once all IDs and custom acts exist, the InitIds postfix replaces them with every act at
    // the relevant index, including alternatives from other mods.
    protected static ActModel[] Act1 => _act1 ??= [ModelDb.Act<Overgrowth>()];
    protected static ActModel[] Act2 => _act2 ??= [ModelDb.Act<Hive>()];
    protected static ActModel[] Act3 => _act3 ??= [ModelDb.Act<Glory>()];

    internal static void ResolveActs()
    {
        ActModel[] acts = ModelDb.Acts.ToArray();
        _act1 = acts.Where(act => act.Index == 0).ToArray();
        _act2 = acts.Where(act => act.Index == 1).ToArray();
        _act3 = acts.Where(act => act.Index == 2).ToArray();
        if (_act1.Length == 0 || _act2.Length == 0 || _act3.Length == 0)
            throw new InvalidOperationException("Spire1Events could not resolve all three act indices.");
    }
}

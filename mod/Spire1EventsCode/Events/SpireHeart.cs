using System.Collections.Generic;
using System.Threading.Tasks;
using BaseLib.Utils.Attributes;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Spire1Events.Events;
// Legacy SPIRE1-SPIRE_HEART model, kept only so saves that reference its model ID keep parsing.
// It has no playable content: every host path that would start, resume, preload or render the old
// room refuses explicitly, and no replacement ending is chosen from here.

[CustomID("SPIRE1-SPIRE_HEART")]
public sealed class SpireHeart : LegacyEvent
{
    private const string RetiredMessage =
        "Spire1Events: SPIRE1-SPIRE_HEART is a retired model kept only for save parsing; its room cannot be entered, resumed or preloaded.";

    public SpireHeart() : base(autoAdd: false) { }

    public override bool IsShared => true;
    public override EventLayoutType LayoutType => EventLayoutType.Custom;

    // Asset preloading calls this before the room is entered; refusing here keeps the deleted
    // layout, Spine and option assets from ever being requested by the old heart room.
    public override IEnumerable<string> GetAssetPaths(IRunState runState) => throw Retired();

    // BeginEvent awaits this before CalculateVars and SetInitialEventState, so normal and
    // pre-finished entry are both refused before any variable or option exists.
    protected override Task BeforeEventStarted(bool isPreFinished) => throw Retired();

    protected override IReadOnlyList<EventOption> GenerateInitialOptions() => throw Retired();

    // ResumeEvents calls this when a save re-enters the old room after another room.
    public override Task Resume(AbstractRoom exitedRoom) => throw Retired();

    private static NotSupportedException Retired() => new(RetiredMessage);
}

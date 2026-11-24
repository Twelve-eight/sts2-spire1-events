using BaseLib.Config;

namespace Spire1Events.Config;

[ConfigHoverTipsByDefault]
internal sealed class EventsConfig : SimpleModConfig
{
    public static bool EnableEventsNextRun { get; set; } = true;
}

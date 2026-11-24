using System;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Events;
using Spire1Events.Events;

namespace Spire1Events;

/// <summary>Paths in the privately prepared Spire1Events resource pack.</summary>
public static class EventArt
{
    public static string PortraitPath(string portraitFile) => Required(portraitFile switch
    {
        "addict.jpg" => "res://Spire1Events/images/events/addict.png",
        "backToBasics.jpg" => "res://Spire1Events/images/events/backToBasics.png",
        "drugDealer.jpg" => "res://Spire1Events/images/events/drugDealer.png",
        "fountain.jpg" => "res://Spire1Events/images/events/fountain.png",
        "selfNote.jpg" => "res://Spire1Events/images/events/selfNote.png",
        "facelessTrader.jpg" => "res://Spire1Events/images/events/facelessTrader.png",
        _ => throw new ArgumentException($"Unknown original event portrait: '{portraitFile}'.", nameof(portraitFile))
    });

    public static string CardPortraitPath(string portraitFile) => Required(portraitFile switch
    {
        "jax-small.png" => "res://Spire1Events/images/card_portraits/jax-small.png",
        "jax.png" => "res://Spire1Events/images/card_portraits/jax.png",
        _ => throw new ArgumentException($"Unknown original card portrait: '{portraitFile}'.", nameof(portraitFile))
    });

    public static string RelicIconPath(string iconFile) => Required(iconFile switch
    {
        "mutagen.png" => "res://Spire1Events/images/relics/mutagen.png",
        _ => throw new ArgumentException($"Unknown original relic icon: '{iconFile}'.", nameof(iconFile))
    });

    public static string RelicOutlinePath(string iconFile) => Required(iconFile switch
    {
        "mutagen.png" => "res://Spire1Events/images/relics/outline/mutagen.png",
        _ => throw new ArgumentException($"Unknown original relic outline: '{iconFile}'.", nameof(iconFile))
    });

    public static string RelicLargeIconPath(string iconFile) => Required(iconFile switch
    {
        "mutagen.png" => "res://Spire1Events/images/largeRelics/mutagen.png",
        _ => throw new ArgumentException($"Unknown original large relic icon: '{iconFile}'.", nameof(iconFile))
    });

    public static string PowerIconPath(string iconName) => Required(iconName switch
    {
        "flex" => "res://Spire1Events/images/powers/flex.png",
        _ => throw new ArgumentException($"Unknown original power icon: '{iconName}'.", nameof(iconName))
    });

    public static string PowerLargeIconPath(string iconName) => Required(iconName switch
    {
        "flex" => "res://Spire1Events/images/powers/big/flex.png",
        _ => throw new ArgumentException($"Unknown original large power icon: '{iconName}'.", nameof(iconName))
    });

    public static string SoundPath(string soundKey) => Required(soundKey switch
    {
        "EVENT_ANCIENT" => "res://Spire1Events/audio/sound/STS_SFX_AncientWriting_v1.ogg",
        "EVENT_FOUNTAIN" => "res://Spire1Events/audio/sound/STS_SFX_CursedTome_v1.ogg",
        "SHRINE" => "res://Spire1Events/audio/music/STS_Shrine_NewMix_v1.ogg",
        _ => throw new ArgumentException($"Unknown original event sound: '{soundKey}'.", nameof(soundKey))
    }, "AudioStream");

    private static string Required(string resourcePath, string resourceType = "Texture2D")
    {
        if (!ResourceLoader.Exists(resourcePath, resourceType))
        {
            throw new InvalidOperationException(
                $"Missing Spire1Events art '{resourcePath}'. Import the original assets and build the private resource pack before starting the game.");
        }

        return resourcePath;
    }
}

// The host's default portrait is a 2560x1200 panorama centered behind the text.
// Original event art is square: give it the left column, without replacing the
// host's localized text, option buttons, controller navigation or hover tips.
[HarmonyPatch(typeof(NEventLayout), nameof(NEventLayout.SetEvent))]
internal static class LegacyPortraitLayoutPatch
{
    private static readonly ConditionalWeakTable<NEventLayout, PortraitState> Active = new();

    [HarmonyPrefix]
    private static void RestoreBeforeOtherEvents(NEventLayout __instance, EventModel eventModel)
    {
        if (UsesLegacyPortrait(eventModel) || !Active.TryGetValue(__instance, out PortraitState? state))
            return;
        state.Restore();
        Active.Remove(__instance);
    }

    [HarmonyPostfix]
    private static void PlaceLegacyPortrait(NEventLayout __instance, EventModel eventModel)
    {
        if (!UsesLegacyPortrait(eventModel))
            return;
        TextureRect portrait = __instance.GetNodeOrNull<TextureRect>("%Portrait")
            ?? throw new InvalidOperationException("Spire1Events: the default event layout has no portrait node.");
        if (Active.TryGetValue(__instance, out PortraitState? state) && !ReferenceEquals(state.Portrait, portrait))
        {
            state.Restore();
            Active.Remove(__instance);
            state = null;
        }
        if (state == null)
        {
            state = new PortraitState(portrait);
            Active.Add(__instance, state);
        }
        state.Place();
    }

    private static bool UsesLegacyPortrait(EventModel model) =>
        model is LegacyEvent and not SpireHeart && model.GetType().Assembly == typeof(LegacyEvent).Assembly &&
        model.LayoutType == EventLayoutType.Default;

    private sealed class PortraitState
    {
        internal readonly TextureRect Portrait;
        private readonly float _left, _top, _right, _bottom;
        private readonly float _offsetLeft, _offsetTop, _offsetRight, _offsetBottom;
        private readonly Vector2 _scale, _pivot;
        private readonly TextureRect.ExpandModeEnum _expand;
        private readonly TextureRect.StretchModeEnum _stretch;
        private readonly Control.MouseFilterEnum _mouseFilter;

        internal PortraitState(TextureRect portrait)
        {
            Portrait = portrait;
            _left = portrait.AnchorLeft;
            _top = portrait.AnchorTop;
            _right = portrait.AnchorRight;
            _bottom = portrait.AnchorBottom;
            _offsetLeft = portrait.OffsetLeft;
            _offsetTop = portrait.OffsetTop;
            _offsetRight = portrait.OffsetRight;
            _offsetBottom = portrait.OffsetBottom;
            _scale = portrait.Scale;
            _pivot = portrait.PivotOffset;
            _expand = portrait.ExpandMode;
            _stretch = portrait.StretchMode;
            _mouseFilter = portrait.MouseFilter;
        }

        internal void Place()
        {
            // Anchors, rather than a fixed 800px square, follow the actual layout size.
            // KeepAspectCentered shows the entire 600x600 image without cropping.
            Portrait.AnchorLeft = 0.04f;
            Portrait.AnchorTop = 0.14f;
            Portrait.AnchorRight = 0.45f;
            Portrait.AnchorBottom = 0.86f;
            Portrait.OffsetLeft = Portrait.OffsetTop = Portrait.OffsetRight = Portrait.OffsetBottom = 0f;
            Portrait.Scale = Vector2.One;
            Portrait.PivotOffset = Vector2.Zero;
            Portrait.ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize;
            Portrait.StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered;
            Portrait.MouseFilter = Control.MouseFilterEnum.Ignore;
        }

        internal void Restore()
        {
            if (!GodotObject.IsInstanceValid(Portrait))
                return;
            Portrait.AnchorLeft = _left;
            Portrait.AnchorTop = _top;
            Portrait.AnchorRight = _right;
            Portrait.AnchorBottom = _bottom;
            Portrait.OffsetLeft = _offsetLeft;
            Portrait.OffsetTop = _offsetTop;
            Portrait.OffsetRight = _offsetRight;
            Portrait.OffsetBottom = _offsetBottom;
            Portrait.Scale = _scale;
            Portrait.PivotOffset = _pivot;
            Portrait.ExpandMode = _expand;
            Portrait.StretchMode = _stretch;
            Portrait.MouseFilter = _mouseFilter;
        }
    }
}

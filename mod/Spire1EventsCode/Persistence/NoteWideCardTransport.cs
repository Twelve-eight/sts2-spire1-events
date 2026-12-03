using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using BaseLib.Patches.Saves;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Spire1Events.Persistence;

/// <summary>
/// A BaseLib card extension carries a full current game-JSON image for note cards and cards whose
/// native packet fields would narrow. The extension contributes a presence bit to every card packet.
/// All peers must establish the same extension protocol before exchanging card packets.
/// </summary>
internal static class NoteWideCard
{
    internal const string Key = "Spire1Events.NoteCardWireImage.v1";
    private const string Marker = "Spire1Events.NoteCardMarker.v1";
    private const string Prefix = "Spire1Events.NoteCardImage.v1:";
    private const int MaxImageBytes = 256 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly ConditionalWeakTable<CardModel, Tag> Marked = new();
    private static readonly ConditionalWeakTable<SerializableCard, object> SerializationLocks = new();
    [ThreadStatic] private static int _tolerantNoteSlotDecodeDepth;
    private static bool _initialized;

    internal static IDisposable AllowTolerantNoteSlotDecode()
    {
        _tolerantNoteSlotDecodeDepth++;
        return new TolerantNoteSlotDecodeScope();
    }

    private sealed class TolerantNoteSlotDecodeScope : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _tolerantNoteSlotDecodeDepth--;
        }
    }

    private sealed class Tag
    {
        internal string? ExpectedImage;
    }

    internal static void Initialize()
    {
        if (_initialized)
            return;
        var metadataReady = typeof(ExtendedSaveHandlers<CardModel, SerializableCard>).GetField(
            "_initializedSaveProps", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("Cannot inspect BaseLib card save registration state.");
        if (metadataReady.GetValue(null) is not bool alreadyInitialized || alreadyInitialized)
            throw new InvalidOperationException("Note card transport was registered after card save metadata initialization.");
        ExtendedSaveHandlers<CardModel, SerializableCard>.RegisterSave<string>(Key,
            card => Marked.TryGetValue(card, out _) ? Marker : null,
            RestoreMarker,
            WriteImage,
            ReadImage);
        _initialized = true;
    }

    internal static void Mark(CardModel card)
    {
        if (!_initialized)
            throw new InvalidOperationException("Note card transport was not initialized.");
        Marked.GetValue(card, static _ => new Tag());
    }

    private static void RestoreMarker(CardModel card, string? payload)
    {
        if (payload == null || payload == Marker)
            throw new InvalidDataException("A complete note card image is required to restore its marker.");
        string body = ReadPayload(payload);
        Tag tag = Marked.GetValue(card, static _ => new Tag());
        tag.ExpectedImage = body;
    }

    private static void WriteImage(string value, PacketWriter writer)
    {
        if (value == Marker || StrictUtf8.GetByteCount(value) > MaxImageBytes)
            throw new InvalidDataException("The note card image is missing or exceeds the packet limit.");
        writer.WriteString(value);
    }

    private static string ReadImage(PacketReader reader)
    {
        NoteProtocolHandshake.RequireUnchanged(markedCard: true);
        int length = reader.ReadInt();
        long bitsRemaining = (long)reader.Buffer.Length * 8 - reader.BitPosition;
        if (length <= 0 || length > MaxImageBytes || (long)length * 8 > bitsRemaining)
            throw new InvalidDataException("The note card image packet length is invalid.");
        var bytes = new byte[length];
        reader.ReadBytes(bytes, length);
        string payload = StrictUtf8.GetString(bytes);
        _ = ReadPayload(payload);
        return payload;
    }

    private static string? GetImage(SerializableCard save)
    {
        var data = ExtendedSaveHandlers<CardModel, SerializableCard>.ExtendedData[save];
        if (!data.Dictionaries.TryGetValue(typeof(string), out IDictionary? dictionary))
            return null;
        return dictionary.Contains(Key) ? dictionary[Key] as string
            ?? throw new InvalidDataException("The note card image has an invalid type.") : null;
    }

    private static void Capture(CardModel card, SerializableCard save)
    {
        bool marked = Marked.TryGetValue(card, out _);
        if (!marked && !NeedsWideImage(save, 0))
            return;
        var data = ExtendedSaveHandlers<CardModel, SerializableCard>.ExtendedData[save];
        var strings = data.DictForType<string>();
        if (marked && (!strings.TryGetValue(Key, out string? value) || value != Marker))
            throw new InvalidDataException("The note card marker was not registered by BaseLib.");
        if (!marked)
        {
            Mark(card);
            if (!strings.TryAdd(Key, Marker))
                throw new InvalidDataException("The card image extension was already present.");
        }
        // BaseLib loads card extensions at SavedProperties.Fill. Keep an empty holder even if the
        // card has no native properties, so the extension setter is reached on reconstruction.
        save.Props ??= new SavedProperties();
        string body = Serialize(save);
        string digest = Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(body)));
        string payload = Prefix + digest + ":" + body;
        if (StrictUtf8.GetByteCount(payload) > MaxImageBytes)
            throw new InvalidDataException("The note card image exceeds the packet limit.");
        strings[Key] = payload;
    }

    private static bool NeedsWideImage(SerializableCard card, int depth)
    {
        if (depth > 32)
            throw new InvalidDataException("The saved card contains a recursive or excessively deep card graph.");
        if (card.CurrentUpgradeLevel is < 0 or > 255 || card.FloorAddedToDeck is < 0 or > 255)
            return true;
        if (card.Enchantment is { } enchantment &&
            (enchantment.Amount is < 0 or > 255 || NeedsWideImage(enchantment.Props, depth)))
            return true;
        return NeedsWideImage(card.Props, depth);
    }

    private static bool NeedsWideImage(SavedProperties? props, int depth)
    {
        if (props == null)
            return false;
        if ((props.ints?.Count ?? 0) > 255 || (props.intArrays?.Count ?? 0) > 255 ||
            (props.bools?.Count ?? 0) > 255 || (props.modelIds?.Count ?? 0) > 255 ||
            (props.cards?.Count ?? 0) > 255 || (props.cardArrays?.Count ?? 0) > 255 ||
            (props.strings?.Count ?? 0) > 255)
            return true;
        if (props.cards != null)
            foreach (var property in props.cards)
                if (property.value == null || NeedsWideImage(property.value, depth + 1))
                    return true;
        if (props.cardArrays != null)
            foreach (var property in props.cardArrays)
            {
                if (property.value == null)
                    return true;
                foreach (SerializableCard nested in property.value)
                    if (nested == null || NeedsWideImage(nested, depth + 1))
                        return true;
            }
        return false;
    }

    internal static bool TryReadPayload(string payload, out string body)
    {
        body = string.Empty;
        if (!payload.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        int digestStart = Prefix.Length;
        int bodyStart = digestStart + 65;
        if (payload.Length <= bodyStart || payload[digestStart + 64] != ':')
            return false;
        string candidate = payload.Substring(bodyStart);
        string digest = Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(candidate)));
        if (!string.Equals(payload.Substring(digestStart, 64), digest, StringComparison.Ordinal))
            return false;
        body = candidate;
        return true;
    }

    private static string ReadPayload(string payload)
    {
        if (!payload.StartsWith(Prefix, StringComparison.Ordinal))
            throw new InvalidDataException("The note card image has an unsupported format.");
        int digestStart = Prefix.Length;
        int bodyStart = digestStart + 65;
        if (payload.Length <= bodyStart || payload[digestStart + 64] != ':')
            throw new InvalidDataException("The note card image is truncated.");
        string body = payload.Substring(bodyStart);
        string digest = Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(body)));
        if (!string.Equals(payload.Substring(digestStart, 64), digest, StringComparison.Ordinal))
            throw new InvalidDataException("The note card image checksum does not match.");
        return body;
    }

    private static SerializableCard ParseImage(string payload, ModelId? expectedId)
    {
        string body = ReadPayload(payload);
        SerializableCard image = JsonSerializer.Deserialize(body, JsonSerializationUtility.GetTypeInfo<SerializableCard>())
            ?? throw new InvalidDataException("The note card image is empty.");
        if (expectedId == null || image.Id == null || !expectedId.Equals(image.Id) || GetImage(image) != Marker ||
            ModelDb.GetByIdOrNull<CardModel>(image.Id) == null)
            throw new InvalidDataException("The note card image has a different or unavailable model.");
        if (image.Enchantment != null && (image.Enchantment.Id == null ||
            ModelDb.GetByIdOrNull<EnchantmentModel>(image.Enchantment.Id) == null))
            throw new InvalidDataException("The note card image has an unavailable enchantment.");
        NoteCardCodec.ValidateNestedRoundTrip(image);
        if (!Equivalent(body, Serialize(image)))
            throw new InvalidDataException("The note card image contains unrecognized saved data.");
        ValidateRegisteredExtensions(image);
        return image;
    }

    private static void ValidateRegisteredExtensions(SerializableCard image)
    {
        var data = ExtendedSaveHandlers<CardModel, SerializableCard>.ExtendedData[image];
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in ExtendedSaveHandlers<CardModel, SerializableCard>.RegisteredSaves)
            known.Add(entry.Id);
        foreach (IDictionary dictionary in data.Dictionaries.Values)
            foreach (object key in dictionary.Keys)
                if (key is not string name || !known.Contains(name))
                    throw new InvalidDataException("The note card image requires an unavailable card extension.");
    }

    /// <summary>Validate a complete disk/live card and return its unwrapped game-JSON image.</summary>
    internal static SerializableCard Normalize(SerializableCard save, bool allowMarker, out bool marked)
    {
        string? payload = GetImage(save);
        marked = payload != null;
        if (payload == null)
            return save;
        if (payload == Marker)
        {
            if (!allowMarker)
                throw new InvalidDataException("The note card image is missing.");
            return save;
        }
        SerializableCard image = ParseImage(payload, save.Id);
        var strings = ExtendedSaveHandlers<CardModel, SerializableCard>.ExtendedData[save].DictForType<string>();
        strings[Key] = Marker;
        string outer;
        try { outer = Serialize(save); }
        finally { strings[Key] = payload; }
        if (!Equivalent(outer, Serialize(image)))
            throw new InvalidDataException("The note card image is stale or inconsistent with the card.");
        return image;
    }

    private static string Serialize(SerializableCard save) =>
        JsonSerializer.Serialize(save, JsonSerializationUtility.GetTypeInfo<SerializableCard>());

    private static bool Equivalent(string first, string second) =>
        JsonNode.DeepEquals(JsonNode.Parse(first), JsonNode.Parse(second));

    private sealed class WireState
    {
        internal required SerializableCard Card;
        internal required object Gate;
        internal required ExtendedSaveHandlers<CardModel, SerializableCard>.ExtendedSaveData Data;
        internal SavedProperties? Props;
        internal SerializableEnchantment? Enchantment;
        internal int Upgrade;
        internal int? Floor;
        internal bool Restored;

        internal void Restore()
        {
            if (Restored)
                return;
            Card.Props = Props;
            Card.Enchantment = Enchantment;
            Card.CurrentUpgradeLevel = Upgrade;
            Card.FloorAddedToDeck = Floor;
            ExtendedSaveHandlers<CardModel, SerializableCard>.ExtendedData[Card] = Data;
            Restored = true;
            Monitor.Exit(Gate);
        }
    }

    [HarmonyPatch(typeof(CardModel), nameof(CardModel.ToSerializable))]
    private static class CaptureImage
    {
        [HarmonyAfter("BaseLib")]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(CardModel __instance, SerializableCard __result) => Capture(__instance, __result);
    }

    [HarmonyPatch(typeof(SerializableCard), nameof(SerializableCard.Serialize))]
    private static class WriteWireImage
    {
        private static void Prefix(SerializableCard __instance, out WireState? __state)
        {
            __state = null;
            string? payload = GetImage(__instance);
            NoteProtocolHandshake.RequireUnchanged(markedCard: payload != null);
            if (payload == null)
                return;
            object gate = SerializationLocks.GetValue(__instance, static _ => new object());
            Monitor.Enter(gate);
            var state = new WireState
            {
                Card = __instance,
                Gate = gate,
                Data = ExtendedSaveHandlers<CardModel, SerializableCard>.ExtendedData[__instance],
                Props = __instance.Props,
                Enchantment = __instance.Enchantment,
                Upgrade = __instance.CurrentUpgradeLevel,
                Floor = __instance.FloorAddedToDeck
            };
            try
            {
                payload = GetImage(__instance) ?? throw new InvalidDataException("The note card image disappeared.");
                _ = Normalize(__instance, allowMarker: false, out _);
                var shell = new ExtendedSaveHandlers<CardModel, SerializableCard>.ExtendedSaveData();
                shell.DictForType<string>()[Key] = payload;
                __instance.Props = null;
                __instance.Enchantment = null;
                __instance.CurrentUpgradeLevel = 0;
                __instance.FloorAddedToDeck = null;
                ExtendedSaveHandlers<CardModel, SerializableCard>.ExtendedData[__instance] = shell;
                __state = state;
            }
            catch
            {
                state.Restore();
                throw;
            }
        }

        [HarmonyAfter("BaseLib")]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(WireState? __state) => __state?.Restore();

        private static Exception? Finalizer(Exception? __exception, WireState? __state)
        {
            __state?.Restore();
            return __exception;
        }
    }

    [HarmonyPatch(typeof(SerializableCard), nameof(SerializableCard.Deserialize))]
    private static class ReadWireImage
    {
        private static void Prefix() => NoteProtocolHandshake.RequireUnchanged(markedCard: false);

        [HarmonyAfter("BaseLib")]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(SerializableCard __instance)
        {
            string? payload = GetImage(__instance);
            if (payload == null)
                return;
            if (__instance.CurrentUpgradeLevel != 0 || __instance.Props != null ||
                __instance.Enchantment != null || __instance.FloorAddedToDeck != null)
                throw new InvalidDataException("The note card packet shell is inconsistent.");
            var shellData = ExtendedSaveHandlers<CardModel, SerializableCard>.ExtendedData[__instance];
            foreach (var pair in shellData.Dictionaries)
                foreach (object key in pair.Value.Keys)
                    if (pair.Key != typeof(string) || key is not string name || name != Key)
                        throw new InvalidDataException("The note card packet contains unexpected extensions.");
            SerializableCard image = ParseImage(payload, __instance.Id);
            var imageData = ExtendedSaveHandlers<CardModel, SerializableCard>.ExtendedData[image];
            imageData.DictForType<string>()[Key] = payload;
            __instance.CurrentUpgradeLevel = image.CurrentUpgradeLevel;
            __instance.Props = image.Props;
            __instance.Enchantment = image.Enchantment;
            __instance.FloorAddedToDeck = image.FloorAddedToDeck;
            ExtendedSaveHandlers<CardModel, SerializableCard>.ExtendedData[__instance] = imageData;
        }
    }

    [HarmonyPatch(typeof(CardModel), nameof(CardModel.FromSerializable))]
    private static class VerifyReconstructedCard
    {
        [HarmonyAfter("BaseLib")]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(CardModel __result)
        {
            if (!Marked.TryGetValue(__result, out Tag? tag) || tag.ExpectedImage == null)
                return;
            string expected = tag.ExpectedImage;
            tag.ExpectedImage = null;
            SerializableCard restored = Normalize(__result.ToSerializable(), allowMarker: false, out _);
            string restoredJson = Serialize(restored);
            bool equivalent = _tolerantNoteSlotDecodeDepth > 0
                ? NoteCardCodec.AreSerializedCardsEquivalent(expected, restoredJson, saved: null, owner: null)
                : Equivalent(expected, restoredJson);
            if (!equivalent)
                throw new InvalidDataException("The note card cannot restore all of its saved properties.");
        }
    }

    [HarmonyPatch(typeof(AbstractModel), nameof(AbstractModel.MutableClone))]
    private static class CloneMarker
    {
        private static void Postfix(AbstractModel __instance, AbstractModel __result)
        {
            if (__instance is CardModel source && __result is CardModel clone && Marked.TryGetValue(source, out _))
                Mark(clone);
        }
    }
}

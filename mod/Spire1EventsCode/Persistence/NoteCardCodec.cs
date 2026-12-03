using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Spire1Events.Persistence;

/// <summary>Uses the game's SerializableCard contract, including BaseLib's extended fields.</summary>
public static class NoteCardCodec
{
    private const int MaxCompareDepth = 64;
    private static readonly string[] SavedPropertyBuckets =
    [
        "bools",
        "ints",
        "strings",
        "int_arrays",
        "model_ids",
        "cards",
        "card_arrays"
    ];

    [ThreadStatic] private static bool _validatingNestedRoundTrip;

    public static string Serialize(CardModel card)
    {
        ArgumentNullException.ThrowIfNull(card);
        return JsonSerializer.Serialize(card.ToSerializable(), JsonSerializationUtility.GetTypeInfo<SerializableCard>());
    }

    /// <summary>
    /// Reconstructs an unscoped mutable card. An unknown card, enchantment, or unroundtrippable
    /// non-default property is an error: replacing it with a deprecated model would lose the saved slot.
    /// Benign default-valued mod properties (e.g. BaseLib SavedSpireField defaults or empty save_dict_*
    /// containers from added or removed mods) are tolerated without losing real card state.
    /// </summary>
    public static CardModel Deserialize(string json, Player owner)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(owner);
        SerializableCard saved = JsonSerializer.Deserialize(json, JsonSerializationUtility.GetTypeInfo<SerializableCard>())
            ?? throw new InvalidDataException("The saved note card is empty.");
        ValidateDependencies(saved);
        NormalizeAndValidateNestedCards(saved, owner);

        CardModel card;
        using (NoteWideCard.AllowTolerantNoteSlotDecode())
            card = CardModel.FromSerializable(saved);
        card.Owner = owner;
        try
        {
            string restored = Serialize(card);
            if (!AreSerializedCardsEquivalent(json, restored, saved, owner))
                throw new InvalidDataException("The saved note card contains properties that cannot be restored losslessly.");
        }
        finally
        {
            card.Owner = null!;
        }
        return card;
    }

    /// <summary>Checks every card and enchantment referenced by saved card properties.</summary>
    public static void ValidateDependencies(SerializableCard saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        foreach (SerializableCard card in NestedCards(saved, includeRoot: true))
        {
            if (card.Id == null)
                throw new InvalidDataException("A saved note card has no model ID.");
            CardModel canonical = ModelDb.GetByIdOrNull<CardModel>(card.Id)
                ?? throw new InvalidDataException($"The saved note card model {card.Id} is unavailable.");
            if (card.CurrentUpgradeLevel < 0 || card.CurrentUpgradeLevel > canonical.MaxUpgradeLevel)
                throw new InvalidDataException("A saved note card has an invalid upgrade level.");
            if (card.Enchantment != null && (card.Enchantment.Id == null ||
                ModelDb.GetByIdOrNull<EnchantmentModel>(card.Enchantment.Id) == null))
                throw new InvalidDataException("A saved note card's enchantment model is unavailable.");
        }
    }

    /// <summary>Validates nested cards with the game's reconstruction and serialization path.</summary>
    public static void ValidateNestedRoundTrip(SerializableCard saved, Player? owner = null)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ValidateDependencies(saved);
        if (_validatingNestedRoundTrip)
            return;
        _validatingNestedRoundTrip = true;
        try
        {
            foreach (SerializableCard nested in NestedCards(saved))
            {
                CardModel restored = CardModel.FromSerializable(nested);
                if (owner != null)
                    restored.Owner = owner;
                try
                {
                    JsonNode? originalNode = JsonSerializer.SerializeToNode(nested, JsonSerializationUtility.GetTypeInfo<SerializableCard>());
                    JsonNode? restoredNode = JsonSerializer.SerializeToNode(restored.ToSerializable(), JsonSerializationUtility.GetTypeInfo<SerializableCard>());
                    if (!AreCardNodesEquivalent(originalNode, restoredNode, nested, owner, 0))
                        throw new InvalidDataException("A nested note card cannot be restored losslessly.");
                }
                finally
                {
                    if (owner != null)
                        restored.Owner = null!;
                }
            }
        }
        finally
        {
            _validatingNestedRoundTrip = false;
        }
    }

    private static void NormalizeAndValidateNestedCards(SerializableCard root, Player? owner)
    {
        if (_validatingNestedRoundTrip)
            return;
        _validatingNestedRoundTrip = true;
        try
        {
            var active = new HashSet<SerializableCard>(ReferenceEqualityComparer.Instance);
            int count = 0;
            using (NoteWideCard.AllowTolerantNoteSlotDecode())
                NormalizeChildren(root, 0);

            void NormalizeChildren(SerializableCard card, int depth)
            {
                if (card == null || depth > MaxCompareDepth || ++count > 16384 || !active.Add(card))
                    throw new InvalidDataException("A saved note card contains invalid or cyclic nested cards.");
                try
                {
                    NormalizeProperties(card.Props, depth + 1);
                    NormalizeProperties(card.Enchantment?.Props, depth + 1);
                }
                finally
                {
                    active.Remove(card);
                }
            }

            void NormalizeProperties(SavedProperties? properties, int depth)
            {
                if (properties?.cards != null)
                {
                    for (int i = 0; i < properties.cards.Count; i++)
                    {
                        var item = properties.cards[i];
                        SerializableCard normalized = NormalizeSingle(item.value, depth);
                        properties.cards[i] = new SavedProperties.SavedProperty<SerializableCard>(item.name, normalized);
                    }
                }
                if (properties?.cardArrays != null)
                {
                    for (int i = 0; i < properties.cardArrays.Count; i++)
                    {
                        var item = properties.cardArrays[i];
                        if (item.value == null)
                            throw new InvalidDataException("A saved note card array is null.");
                        var normalizedArr = new SerializableCard[item.value.Length];
                        for (int j = 0; j < item.value.Length; j++)
                            normalizedArr[j] = NormalizeSingle(item.value[j], depth);
                        properties.cardArrays[i] = new SavedProperties.SavedProperty<SerializableCard[]>(item.name, normalizedArr);
                    }
                }
            }

            SerializableCard NormalizeSingle(SerializableCard nested, int depth)
            {
                JsonNode? originalNode = JsonSerializer.SerializeToNode(nested, JsonSerializationUtility.GetTypeInfo<SerializableCard>());
                NormalizeChildren(nested, depth);
                CardModel restored = CardModel.FromSerializable(nested);
                if (owner != null)
                    restored.Owner = owner;
                try
                {
                    SerializableCard normalized = restored.ToSerializable();
                    JsonNode? restoredNode = JsonSerializer.SerializeToNode(normalized, JsonSerializationUtility.GetTypeInfo<SerializableCard>());
                    if (!AreCardNodesEquivalent(originalNode, restoredNode, nested, owner, 0))
                        throw new InvalidDataException("A nested note card cannot be restored losslessly.");
                    return normalized;
                }
                finally
                {
                    if (owner != null)
                        restored.Owner = null!;
                }
            }
        }
        finally
        {
            _validatingNestedRoundTrip = false;
        }
    }

    internal static bool AreSerializedCardsEquivalent(string originalJson, string restoredJson, SerializableCard? saved, Player? owner)
    {
        JsonNode? originalNode = JsonNode.Parse(originalJson);
        JsonNode? restoredNode = JsonNode.Parse(restoredJson);
        return AreCardNodesEquivalent(originalNode, restoredNode, saved, owner, 0);
    }

    internal static bool AreCardNodesEquivalent(JsonNode? originalNode, JsonNode? restoredNode, SerializableCard? saved, Player? owner, int depth)
    {
        if (depth > MaxCompareDepth)
            return false;
        if (JsonNode.DeepEquals(originalNode, restoredNode))
            return true;
        if (originalNode is not JsonObject orig || restoredNode is not JsonObject rest)
            return false;
        JsonObject? baseline = BuildBaselineCardNode(saved, orig, owner, out Type? cardModelType, out Type? enchantModelType);
        return AreCardObjectsEquivalent(orig, rest, baseline, cardModelType, enchantModelType, owner, depth);
    }

    private static JsonObject? BuildBaselineCardNode(SerializableCard? saved, JsonObject orig, Player? owner,
        out Type? cardModelType, out Type? enchantModelType)
    {
        cardModelType = null;
        enchantModelType = null;
        SerializableCard? source = saved;
        if (source == null)
        {
            try
            {
                source = JsonSerializer.Deserialize<SerializableCard>(orig, JsonSerializationUtility.GetTypeInfo<SerializableCard>());
            }
            catch (JsonException)
            {
                return null;
            }
            if (source == null)
                return null;
        }
        if (source.Id == null)
            return null;
        CardModel? canonical = ModelDb.GetByIdOrNull<CardModel>(source.Id);
        if (canonical == null || source.CurrentUpgradeLevel < 0 || source.CurrentUpgradeLevel > canonical.MaxUpgradeLevel)
            return null;
        cardModelType = canonical.GetType();
        if (source.Enchantment != null)
        {
            if (source.Enchantment.Id == null)
                return null;
            EnchantmentModel? canonicalEnch = ModelDb.GetByIdOrNull<EnchantmentModel>(source.Enchantment.Id);
            if (canonicalEnch == null)
                return null;
            enchantModelType = canonicalEnch.GetType();
        }
        var minimal = new SerializableCard
        {
            Id = source.Id,
            CurrentUpgradeLevel = source.CurrentUpgradeLevel,
            FloorAddedToDeck = source.FloorAddedToDeck,
            Enchantment = source.Enchantment == null ? null : new SerializableEnchantment
            {
                Id = source.Enchantment.Id,
                Amount = source.Enchantment.Amount
            }
        };
        try
        {
            CardModel baselineCard = CardModel.FromSerializable(minimal);
            if (owner != null)
                baselineCard.Owner = owner;
            try
            {
                return JsonSerializer.SerializeToNode(baselineCard.ToSerializable(), JsonSerializationUtility.GetTypeInfo<SerializableCard>()) as JsonObject;
            }
            finally
            {
                if (owner != null)
                    baselineCard.Owner = null!;
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static bool AreCardObjectsEquivalent(JsonObject orig, JsonObject rest, JsonObject? baseline,
        Type? cardModelType, Type? enchantModelType, Player? owner, int depth)
    {
        if (depth > MaxCompareDepth)
            return false;
        if (JsonNode.DeepEquals(orig, rest))
            return true;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in orig) keys.Add(kv.Key);
        foreach (var kv in rest) keys.Add(kv.Key);

        foreach (string key in keys)
        {
            bool hasOrig = orig.TryGetPropertyValue(key, out JsonNode? origVal);
            bool hasRest = rest.TryGetPropertyValue(key, out JsonNode? restVal);
            JsonNode? baseVal = null;
            bool hasBase = baseline != null && baseline.TryGetPropertyValue(key, out baseVal);

            switch (key)
            {
                case "id":
                    if (!hasOrig || !hasRest || !JsonNode.DeepEquals(origVal, restVal))
                        return false;
                    break;
                case "current_upgrade_level":
                    if (!TryGetIntOrDefault(hasOrig, origVal, out int origUpg) ||
                        !TryGetIntOrDefault(hasRest, restVal, out int restUpg) ||
                        origUpg != restUpg)
                        return false;
                    break;
                case "floor_added_to_deck":
                    if (!JsonNode.DeepEquals(origVal, restVal))
                        return false;
                    break;
                case "props":
                    if (!AreSavedPropertiesEquivalent(origVal, restVal, baseVal, cardModelType, owner, depth + 1))
                        return false;
                    break;
                case "enchantment":
                    if (!AreEnchantmentsEquivalent(origVal, restVal, baseVal, enchantModelType, owner, depth + 1))
                        return false;
                    break;
                default:
                    if (key.StartsWith("save_dict_", StringComparison.Ordinal))
                    {
                        if (!AreSaveDictEquivalent(key, hasOrig, origVal, hasRest, restVal, hasBase, baseVal, baseline, cardModelType, enchantModelType, owner, depth + 1, allowWireImage: true))
                            return false;
                    }
                    else if (!hasOrig || !hasRest || !JsonNode.DeepEquals(origVal, restVal))
                    {
                        return false;
                    }
                    break;
            }
        }
        return true;
    }

    private static bool AreEnchantmentsEquivalent(JsonNode? origNode, JsonNode? restNode, JsonNode? baseNode,
        Type? enchantModelType, Player? owner, int depth)
    {
        if (origNode == null && restNode == null)
            return true;
        if (origNode is not JsonObject orig || restNode is not JsonObject rest)
            return false;
        JsonObject? baseObj = baseNode as JsonObject;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in orig) keys.Add(kv.Key);
        foreach (var kv in rest) keys.Add(kv.Key);

        foreach (string key in keys)
        {
            bool hasOrig = orig.TryGetPropertyValue(key, out JsonNode? origVal);
            bool hasRest = rest.TryGetPropertyValue(key, out JsonNode? restVal);
            JsonNode? baseVal = null;
            bool hasBase = baseObj != null && baseObj.TryGetPropertyValue(key, out baseVal);

            switch (key)
            {
                case "id":
                    if (!hasOrig || !hasRest || !JsonNode.DeepEquals(origVal, restVal))
                        return false;
                    break;
                case "amount":
                    if (!TryGetIntOrDefault(hasOrig, origVal, out int origAmt) ||
                        !TryGetIntOrDefault(hasRest, restVal, out int restAmt) ||
                        origAmt != restAmt)
                        return false;
                    break;
                case "props":
                    if (!AreSavedPropertiesEquivalent(origVal, restVal, baseVal, enchantModelType, owner, depth + 1))
                        return false;
                    break;
                default:
                    if (key.StartsWith("save_dict_", StringComparison.Ordinal))
                    {
                        if (!AreSaveDictEquivalent(key, hasOrig, origVal, hasRest, restVal, hasBase, baseVal, baseObj, null, enchantModelType, owner, depth + 1, allowWireImage: false))
                            return false;
                    }
                    else if (!hasOrig || !hasRest || !JsonNode.DeepEquals(origVal, restVal))
                    {
                        return false;
                    }
                    break;
            }
        }
        return true;
    }

    private static bool AreSaveDictEquivalent(string dictKey, bool hasOrig, JsonNode? origVal,
        bool hasRest, JsonNode? restVal, bool hasBase, JsonNode? baseVal, JsonObject? cardBaseline,
        Type? cardModelType, Type? enchantModelType, Player? owner, int depth, bool allowWireImage)
    {
        if (hasOrig && hasRest && JsonNode.DeepEquals(origVal, restVal))
            return true;
        if (hasOrig && origVal != null && origVal is not JsonObject)
            return false;
        if (hasRest && restVal != null && restVal is not JsonObject)
            return false;

        JsonObject? origDict = origVal as JsonObject;
        JsonObject? restDict = restVal as JsonObject;
        JsonObject? baseDict = baseVal as JsonObject;

        if (!hasRest || restDict == null)
        {
            if (hasBase && baseDict != null && baseDict.Count > 0)
                return false;
            if (origDict == null)
                return true;
            foreach (var kv in origDict)
                if (!IsBenignDefaultJsonValue(kv.Value))
                    return false;
            return true;
        }
        if (!hasOrig || origDict == null)
        {
            return hasBase && JsonNode.DeepEquals(restVal, baseVal);
        }

        var entryKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in origDict) entryKeys.Add(kv.Key);
        foreach (var kv in restDict) entryKeys.Add(kv.Key);

        foreach (string entryKey in entryKeys)
        {
            bool inOrig = origDict.TryGetPropertyValue(entryKey, out JsonNode? ov);
            bool inRest = restDict.TryGetPropertyValue(entryKey, out JsonNode? rv);
            JsonNode? bv = null;
            bool inBase = baseDict != null && baseDict.TryGetPropertyValue(entryKey, out bv);

            if (inOrig && inRest)
            {
                if (JsonNode.DeepEquals(ov, rv))
                    continue;
                if (allowWireImage && dictKey == "save_dict_String" && entryKey == NoteWideCard.Key &&
                    ov is JsonValue ojv && ojv.TryGetValue(out string? origPayload) && origPayload != null &&
                    rv is JsonValue rjv && rjv.TryGetValue(out string? restPayload) && restPayload != null &&
                    NoteWideCard.TryReadPayload(origPayload, out string origBody) &&
                    NoteWideCard.TryReadPayload(restPayload, out string restBody) &&
                    TryParseJsonObject(origBody, out JsonObject? origBodyObj) &&
                    TryParseJsonObject(restBody, out JsonObject? restBodyObj) &&
                    AreCardObjectsEquivalent(origBodyObj!, restBodyObj!, cardBaseline, cardModelType, enchantModelType, owner, depth + 1))
                {
                    continue;
                }
                return false;
            }
            if (inOrig)
            {
                if (inBase || !IsBenignDefaultJsonValue(ov))
                    return false;
            }
            else
            {
                if (!inBase || !JsonNode.DeepEquals(rv, bv))
                    return false;
            }
        }
        return true;
    }

    private static bool AreSavedPropertiesEquivalent(JsonNode? origPropsNode, JsonNode? restPropsNode,
        JsonNode? basePropsNode, Type? targetModelType, Player? owner, int depth)
    {
        if (depth > MaxCompareDepth)
            return false;
        if (origPropsNode == null && restPropsNode == null)
            return true;
        if (origPropsNode != null && origPropsNode is not JsonObject)
            return false;
        if (restPropsNode != null && restPropsNode is not JsonObject)
            return false;

        JsonObject? origProps = origPropsNode as JsonObject;
        JsonObject? restProps = restPropsNode as JsonObject;
        JsonObject? baseProps = basePropsNode as JsonObject;

        var knownBuckets = new HashSet<string>(SavedPropertyBuckets, StringComparer.Ordinal);
        var extraKeys = new HashSet<string>(StringComparer.Ordinal);
        if (origProps != null)
            foreach (var kv in origProps)
                if (!knownBuckets.Contains(kv.Key))
                    extraKeys.Add(kv.Key);
        if (restProps != null)
            foreach (var kv in restProps)
                if (!knownBuckets.Contains(kv.Key))
                    extraKeys.Add(kv.Key);
        foreach (string extra in extraKeys)
        {
            JsonNode? ov = null;
            JsonNode? rv = null;
            bool hasO = origProps != null && origProps.TryGetPropertyValue(extra, out ov);
            bool hasR = restProps != null && restProps.TryGetPropertyValue(extra, out rv);
            if (!hasO || !hasR || !JsonNode.DeepEquals(ov, rv))
                return false;
        }

        foreach (string bucket in SavedPropertyBuckets)
        {
            if (!TryReadSavedPropertyMap(origProps?[bucket], out Dictionary<string, JsonNode?> origMap) ||
                !TryReadSavedPropertyMap(restProps?[bucket], out Dictionary<string, JsonNode?> restMap) ||
                !TryReadSavedPropertyMap(baseProps?[bucket], out Dictionary<string, JsonNode?> baseMap))
                return false;

            var names = new HashSet<string>(origMap.Keys, StringComparer.Ordinal);
            names.UnionWith(restMap.Keys);

            foreach (string name in names)
            {
                bool inOrig = origMap.TryGetValue(name, out JsonNode? ov);
                bool inRest = restMap.TryGetValue(name, out JsonNode? rv);
                bool inBase = baseMap.TryGetValue(name, out JsonNode? bv);

                if (inOrig && inRest)
                {
                    if (bucket == "cards")
                    {
                        if (!AreCardNodesEquivalent(ov, rv, saved: null, owner, depth + 1))
                            return false;
                    }
                    else if (bucket == "card_arrays")
                    {
                        if (!AreCardArraysEquivalent(ov, rv, owner, depth + 1))
                            return false;
                    }
                    else if (!JsonNode.DeepEquals(ov, rv))
                    {
                        return false;
                    }
                }
                else if (inOrig)
                {
                    if (inBase || targetModelType == null ||
                        targetModelType.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null ||
                        !IsDefaultSavedPropertyValue(bucket, ov))
                        return false;
                }
                else
                {
                    if (!inBase || !JsonNode.DeepEquals(rv, bv))
                        return false;
                }
            }
        }
        return true;
    }

    private static bool AreCardArraysEquivalent(JsonNode? origNode, JsonNode? restNode, Player? owner, int depth)
    {
        if (origNode == null && restNode == null)
            return true;
        if (origNode is not JsonArray origArr || restNode is not JsonArray restArr || origArr.Count != restArr.Count)
            return false;
        for (int i = 0; i < origArr.Count; i++)
            if (!AreCardNodesEquivalent(origArr[i], restArr[i], saved: null, owner, depth + 1))
                return false;
        return true;
    }

    private static bool TryReadSavedPropertyMap(JsonNode? bucketNode, out Dictionary<string, JsonNode?> map)
    {
        map = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        if (bucketNode == null)
            return true;
        if (bucketNode is not JsonArray array)
            return false;
        foreach (JsonNode? item in array)
        {
            if (item is not JsonObject obj || obj.Count != 2 ||
                !obj.TryGetPropertyValue("name", out JsonNode? nameNode) ||
                nameNode is not JsonValue nameVal || !nameVal.TryGetValue(out string? name) ||
                string.IsNullOrEmpty(name) ||
                !obj.TryGetPropertyValue("value", out JsonNode? valNode) ||
                !map.TryAdd(name, valNode))
                return false;
        }
        return true;
    }

    private static bool IsDefaultSavedPropertyValue(string bucket, JsonNode? value) => bucket switch
    {
        "bools" => value is JsonValue jv && jv.TryGetValue(out bool b) && !b,
        "ints" => value is JsonValue jv && jv.TryGetValue(out int i) && i == 0,
        "strings" => value == null || (value is JsonValue jv && jv.TryGetValue(out string? s) && s.Length == 0),
        "int_arrays" => value == null || (value is JsonArray ja && ja.Count == 0),
        "card_arrays" => value == null || (value is JsonArray ja && ja.Count == 0),
        _ => false
    };

    private static bool IsBenignDefaultJsonValue(JsonNode? value)
    {
        if (value == null)
            return true;
        if (value is JsonArray arr)
            return arr.Count == 0;
        if (value is JsonObject obj)
            return obj.Count == 0;
        if (value is JsonValue jv)
        {
            if (jv.TryGetValue(out bool b))
                return !b;
            if (jv.TryGetValue(out long l))
                return l == 0;
            if (jv.TryGetValue(out decimal d))
                return d == 0m;
            if (jv.TryGetValue(out string? s))
                return s.Length == 0;
        }
        return false;
    }

    private static bool TryParseJsonObject(string json, out JsonObject? obj)
    {
        try
        {
            obj = JsonNode.Parse(json) as JsonObject;
            return obj != null;
        }
        catch (JsonException)
        {
            obj = null;
            return false;
        }
    }

    private static bool TryGetIntOrDefault(bool present, JsonNode? node, out int value)
    {
        if (!present || node == null)
        {
            value = 0;
            return true;
        }
        if (node is JsonValue jv && jv.TryGetValue(out int parsed))
        {
            value = parsed;
            return true;
        }
        value = 0;
        return false;
    }

    private static IEnumerable<SerializableCard> NestedCards(SerializableCard root, bool includeRoot = false)
    {
        var active = new HashSet<SerializableCard>(ReferenceEqualityComparer.Instance);
        int count = 0;
        foreach (SerializableCard card in Visit(root, 0))
            if (includeRoot || !ReferenceEquals(card, root))
                yield return card;

        IEnumerable<SerializableCard> Visit(SerializableCard card, int depth)
        {
            if (card == null || depth > 64 || ++count > 16384 || !active.Add(card))
                throw new InvalidDataException("A saved note card contains invalid or cyclic nested cards.");
            yield return card;
            foreach (SerializableCard nested in Properties(card.Props, depth + 1))
                yield return nested;
            foreach (SerializableCard nested in Properties(card.Enchantment?.Props, depth + 1))
                yield return nested;
            active.Remove(card);
        }

        IEnumerable<SerializableCard> Properties(SavedProperties? properties, int depth)
        {
            if (properties?.cards != null)
                foreach (var item in properties.cards)
                    foreach (SerializableCard nested in Visit(item.value, depth))
                        yield return nested;
            if (properties?.cardArrays != null)
                foreach (var item in properties.cardArrays)
                {
                    if (item.value == null)
                        throw new InvalidDataException("A saved note card array is null.");
                    foreach (SerializableCard child in item.value)
                        foreach (SerializableCard nested in Visit(child, depth))
                            yield return nested;
                }
        }
    }
}

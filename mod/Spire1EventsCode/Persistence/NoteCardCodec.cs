using System;
using System.Collections.Generic;
using System.IO;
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
    [ThreadStatic] private static bool _validatingNestedRoundTrip;

    public static string Serialize(CardModel card)
    {
        ArgumentNullException.ThrowIfNull(card);
        return JsonSerializer.Serialize(card.ToSerializable(), JsonSerializationUtility.GetTypeInfo<SerializableCard>());
    }

    /// <summary>
    /// Reconstructs an unscoped mutable card. An unknown card, enchantment, or unroundtrippable
    /// property is an error: replacing it with a deprecated model would lose the saved slot.
    /// </summary>
    public static CardModel Deserialize(string json, Player owner)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(owner);
        SerializableCard saved = JsonSerializer.Deserialize(json, JsonSerializationUtility.GetTypeInfo<SerializableCard>())
            ?? throw new InvalidDataException("The saved note card is empty.");
        ValidateDependencies(saved);
        ValidateNestedRoundTrip(saved, owner);

        CardModel card = CardModel.FromSerializable(saved);
        card.Owner = owner;
        string restored = Serialize(card);
        if (!JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(restored)))
            throw new InvalidDataException("The saved note card contains properties that cannot be restored losslessly.");
        card.Owner = null!;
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
                if (!JsonNode.DeepEquals(
                    JsonSerializer.SerializeToNode(nested, JsonSerializationUtility.GetTypeInfo<SerializableCard>()),
                    JsonSerializer.SerializeToNode(restored.ToSerializable(), JsonSerializationUtility.GetTypeInfo<SerializableCard>())))
                    throw new InvalidDataException("A nested note card cannot be restored losslessly.");
                if (owner != null)
                    restored.Owner = null!;
            }
        }
        finally
        {
            _validatingNestedRoundTrip = false;
        }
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

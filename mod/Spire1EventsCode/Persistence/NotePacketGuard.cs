using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Spire1Events.Persistence;

/// <summary>
/// Fail closed if the host's actual SerializableCard packet would change a deck card. The host uses
/// this packet again during room synchronization and multiplayer load/rejoin, independently of the
/// lossless note-choice message. This check does not claim to repair the host protocol.
/// </summary>
internal static class NotePacketGuard
{
    internal static void RequireLossless(IEnumerable<CardModel> cards)
    {
        foreach (CardModel card in cards)
        {
            SerializableCard original = card.ToSerializable();
            var writer = new PacketWriter();
            writer.Write(original);
            var reader = new PacketReader();
            reader.Reset(writer.Buffer);
            SerializableCard restored = reader.Read<SerializableCard>();
            SerializableCard originalContent = NoteWideCard.Normalize(original, allowMarker: false, out _);
            SerializableCard restoredContent = NoteWideCard.Normalize(restored, allowMarker: false, out _);
            string before = JsonSerializer.Serialize(originalContent, JsonSerializationUtility.GetTypeInfo<SerializableCard>());
            string after = JsonSerializer.Serialize(restoredContent, JsonSerializationUtility.GetTypeInfo<SerializableCard>());
            if (!JsonNode.DeepEquals(JsonNode.Parse(before), JsonNode.Parse(after)))
                throw new InvalidDataException($"Card {card.Id} cannot be synchronized without losing saved fields.");
        }
    }
}

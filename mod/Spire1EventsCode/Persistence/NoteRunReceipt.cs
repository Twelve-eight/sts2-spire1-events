using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BaseLib.Patches.Saves;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Spire1Events.Persistence;

/// <summary>
/// Transaction proofs travel with the run snapshot. The card slot itself is profile scoped and is
/// never stored in the run. A proof is useful only after that snapshot has actually been saved.
/// </summary>
public static class NoteRunReceipt
{
    private const string SaveKey = "Spire1Events.NoteRunReceipts";
    private const string RunIdKey = "Spire1Events.NoteRunId";
    private static readonly ConditionalWeakTable<IRunState, Proofs> RunProofs = new();
    private static readonly object InitLock = new();
    private static bool _initialized;

    private sealed class Proofs
    {
        public readonly SortedDictionary<string, string> Tokens = new(StringComparer.Ordinal);
        public Guid? RunId;
    }

    /// <summary>Called once during mod initialization, before game save metadata is created.</summary>
    public static void Initialize()
    {
        lock (InitLock)
        {
            if (_initialized)
                return;
            var metadataReady = typeof(ExtendedSaveHandlers<IRunState, SerializableRun>).GetField(
                "_initializedSaveProps", BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new InvalidOperationException("Cannot inspect BaseLib run save registration state.");
            if (metadataReady.GetValue(null) is not bool alreadyInitialized || alreadyInitialized)
                throw new InvalidOperationException("Note transaction proofs were registered after run save metadata initialization.");

            ExtendedSaveHandlers<IRunState, SerializableRun>.RegisterSave<string>(
                SaveKey,
                run => Encode(RunProofs.GetValue(run, static _ => new Proofs()).Tokens),
                (run, value) => DecodeInto(RunProofs.GetValue(run, static _ => new Proofs()).Tokens, value),
                (value, writer) => writer.WriteString(value),
                reader => reader.ReadString());
            ExtendedSaveHandlers<IRunState, SerializableRun>.RegisterSave<string>(
                RunIdKey,
                run => RunProofs.GetValue(run, static _ => new Proofs()).RunId?.ToString("N"),
                (run, value) => SetRunId(run, ParseRunId(value)),
                (value, writer) => writer.WriteString(value),
                reader => reader.ReadString());
            NoteWideCard.Initialize();
            NoteRunIdentity.Initialize();
            NoteCommitCoordinator.Initialize();
            _initialized = true;
        }
    }

    public static Guid? GetRunId(IRunState run)
    {
        EnsureInitialized();
        return RunProofs.GetValue(run, static _ => new Proofs()).RunId;
    }

    public static Guid? GetRunId(SerializableRun save)
    {
        EnsureInitialized();
        var data = ExtendedSaveHandlers<IRunState, SerializableRun>.ExtendedData[save];
        return data.DictForType<string>().TryGetValue(RunIdKey, out string? value) ? ParseRunId(value) : null;
    }

    public static void SetRunId(IRunState run, Guid id)
    {
        if (id == Guid.Empty)
            throw new InvalidOperationException("The note source run ID is empty.");
        var proofs = RunProofs.GetValue(run, static _ => new Proofs());
        if (proofs.RunId.HasValue && proofs.RunId.Value != id)
            throw new InvalidOperationException("The note source run ID changed.");
        proofs.RunId = id;
    }

    private static Guid ParseRunId(string? value)
    {
        if (!Guid.TryParseExact(value, "N", out Guid id) || id == Guid.Empty || value != id.ToString("N"))
            throw new InvalidOperationException("The saved note source run ID is malformed.");
        return id;
    }

    public static void Record(IRunState run, Guid transactionId, Player owner)
    {
        EnsureInitialized();
        if (transactionId == Guid.Empty || owner.RunState != run)
            throw new ArgumentException("A note transaction needs a non-empty ID and an owner in the source run.");
        string key = transactionId.ToString("N");
        string value = owner.NetId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" +
            DeckHash(SerializeDeck(owner.Deck.Cards));
        var tokens = RunProofs.GetValue(run, static _ => new Proofs()).Tokens;
        if (tokens.TryGetValue(key, out string? previous) && previous != value)
            throw new InvalidOperationException("The note transaction proof changed.");
        tokens[key] = value;
    }

    public static bool Contains(IRunState run, Guid transactionId)
    {
        EnsureInitialized();
        return RunProofs.GetValue(run, static _ => new Proofs()).Tokens.ContainsKey(transactionId.ToString("N"));
    }

    internal static string? StateToken(IRunState run, Guid transactionId)
    {
        EnsureInitialized();
        return RunProofs.GetValue(run, static _ => new Proofs()).Tokens.TryGetValue(transactionId.ToString("N"), out string? token)
            ? token : null;
    }

    public static bool Contains(SerializableRun save, Guid transactionId)
    {
        EnsureInitialized();
        var data = ExtendedSaveHandlers<IRunState, SerializableRun>.ExtendedData[save];
        if (!data.DictForType<string>().TryGetValue(SaveKey, out string? encoded))
            return false;
        var proofs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        DecodeInto(proofs, encoded);
        return proofs.ContainsKey(transactionId.ToString("N"));
    }

    internal static string? SavedToken(SerializableRun save, Guid transactionId)
    {
        EnsureInitialized();
        var data = ExtendedSaveHandlers<IRunState, SerializableRun>.ExtendedData[save];
        if (!data.DictForType<string>().TryGetValue(SaveKey, out string? encoded))
            return null;
        var proofs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        DecodeInto(proofs, encoded);
        return proofs.TryGetValue(transactionId.ToString("N"), out string? token) ? token : null;
    }

    /// <summary>Check the proof against the exact owner deck in the persisted snapshot.</summary>
    public static bool MatchesSavedDeck(SerializableRun save, Guid transactionId, ulong ownerId)
    {
        EnsureInitialized();
        var data = ExtendedSaveHandlers<IRunState, SerializableRun>.ExtendedData[save];
        if (!data.DictForType<string>().TryGetValue(SaveKey, out string? encoded))
            return false;
        var proofs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        DecodeInto(proofs, encoded);
        if (!proofs.TryGetValue(transactionId.ToString("N"), out string? expected))
            return false;
        foreach (SerializablePlayer player in save.Players)
        {
            if (player.NetId != ownerId)
                continue;
            string actual = ownerId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + DeckHash(player.Deck);
            return string.Equals(expected, actual, StringComparison.Ordinal);
        }
        return false;
    }

    private static IEnumerable<SerializableCard> SerializeDeck(IEnumerable<CardModel> cards)
    {
        foreach (CardModel card in cards)
            yield return card.ToSerializable();
    }

    internal static string DeckHash(IEnumerable<SerializableCard> cards)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] length = new byte[sizeof(int)];
        foreach (SerializableCard card in cards)
        {
            SerializableCard content = NoteWideCard.Normalize(card, allowMarker: false, out _);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(content, JsonSerializationUtility.GetTypeInfo<SerializableCard>());
            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string? Encode(SortedDictionary<string, string> tokens)
    {
        if (tokens.Count == 0)
            return null;
        var lines = new List<string>(tokens.Count);
        foreach (var pair in tokens)
            lines.Add(pair.Key + ":" + pair.Value);
        return string.Join('\n', lines);
    }

    private static void DecodeInto(SortedDictionary<string, string> target, string? encoded)
    {
        target.Clear();
        if (encoded == null)
            return;
        if (encoded.Length == 0)
            throw new InvalidOperationException("The note transaction proof is empty.");
        foreach (string line in encoded.Split('\n'))
        {
            string[] fields = line.Split(':');
            if (fields.Length != 3 || !Guid.TryParseExact(fields[0], "N", out Guid id) || id == Guid.Empty ||
                !string.Equals(fields[0], id.ToString("N"), StringComparison.Ordinal) ||
                !ulong.TryParse(fields[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ulong owner) ||
                fields[1] != owner.ToString(System.Globalization.CultureInfo.InvariantCulture) || fields[2].Length != 64)
                throw new InvalidOperationException("The note transaction proof is malformed.");
            foreach (char c in fields[2])
                if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F')))
                    throw new InvalidOperationException("The note transaction deck digest is malformed.");
            if (!target.TryAdd(fields[0], fields[1] + ":" + fields[2]))
                throw new InvalidOperationException("The note transaction proof is duplicated.");
        }
    }

    private static void EnsureInitialized()
    {
        if (!_initialized)
            throw new InvalidOperationException("NoteRunReceipt.Initialize must run before loading a run.");
    }
}

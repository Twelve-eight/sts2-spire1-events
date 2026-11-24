using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using BaseLib.Abstracts;
using BaseLib;
using BaseLib.Patches.Saves;
using BaseLib.Utils;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Spire1Events.Persistence;

/// <summary>
/// BaseLib writes registered extensions in registration order. Put a fingerprint in the existing
/// gameplay-mod handshake list so the host's existing mod-mismatch check rejects a missing or
/// different extension protocol before any run/card packet is read.
/// </summary>
internal static class NoteProtocolHandshake
{
    private const string ProtocolPrefix = "Spire1Events-save-protocol-v2-";
    private static readonly object Gate = new();
    private static string? _frozenFingerprint;
    private static IRegistrySnapshot[]? _frozenRegistries;
    [ThreadStatic] private static int _localCanonicalizationDepth;

    private interface IRegistrySnapshot
    {
        void RequireUnchanged();
    }

    private sealed class RegistrySnapshot<TModel, TSave> : IRegistrySnapshot where TSave : class
    {
        private readonly List<ExtendedSaveInfo<TModel, ExtendedSaveHandlers<TModel, TSave>.ExtendedSaveData>> _live =
            ExtendedSaveHandlers<TModel, TSave>.RegisteredSaves;
        private readonly ExtendedSaveInfo<TModel, ExtendedSaveHandlers<TModel, TSave>.ExtendedSaveData>[] _entries;

        internal RegistrySnapshot() => _entries = _live.ToArray();

        public void RequireUnchanged()
        {
            if (_live.Count != _entries.Length)
                throw new InvalidOperationException("The BaseLib save extension registry changed after the handshake.");
            for (int i = 0; i < _entries.Length; i++)
                if (!ReferenceEquals(_live[i], _entries[i]))
                    throw new InvalidOperationException("The BaseLib save extension order changed after the handshake.");
        }
    }

    internal static void RequireUnchanged(bool markedCard, bool allowLocalCanonicalization = true)
    {
        lock (Gate)
        {
            if (_frozenRegistries == null || _frozenFingerprint == null)
            {
                if (allowLocalCanonicalization && (RunManager.Instance.NetService?.Type is NetGameType.Singleplayer or NetGameType.Replay ||
                    (_localCanonicalizationDepth > 0 && RunManager.Instance.NetService == null)))
                    return;
                throw new InvalidOperationException("The note card protocol has not been established.");
            }
            foreach (IRegistrySnapshot registry in _frozenRegistries)
                registry.RequireUnchanged();
            if (!string.Equals(_frozenFingerprint, Fingerprint(), StringComparison.Ordinal))
                throw new InvalidOperationException("The note save protocol changed after the handshake.");
        }
    }

    private static string FreezeFingerprint()
    {
        lock (Gate)
        {
            if (_frozenRegistries != null)
            {
                foreach (IRegistrySnapshot registry in _frozenRegistries)
                    registry.RequireUnchanged();
                if (!string.Equals(_frozenFingerprint, Fingerprint(), StringComparison.Ordinal))
                    throw new InvalidOperationException("The note save protocol changed after the handshake.");
                return _frozenFingerprint!;
            }
            IRegistrySnapshot[] registries =
            [
                new RegistrySnapshot<CardModel, SerializableCard>(),
                new RegistrySnapshot<RelicModel, SerializableRelic>(),
                new RegistrySnapshot<PotionModel, SerializablePotion>(),
                new RegistrySnapshot<EnchantmentModel, SerializableEnchantment>(),
                new RegistrySnapshot<Player, SerializablePlayer>(),
                new RegistrySnapshot<Reward, SerializableReward>(),
                new RegistrySnapshot<IRunState, SerializableRun>()
            ];
            string fingerprint = Fingerprint();
            foreach (IRegistrySnapshot registry in registries)
                registry.RequireUnchanged();
            _frozenRegistries = registries;
            _frozenFingerprint = fingerprint;
            return fingerprint;
        }
    }

    internal static string Fingerprint()
    {
        Type postInit = typeof(BaseLibMain).Assembly.GetType("BaseLib.Patches.PostModInitPatch")
            ?? throw new InvalidOperationException("BaseLib post-initialization state is unavailable.");
        PropertyInfo enabled = postInit.GetProperty("CanModifyGameplay", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("BaseLib gameplay state is unavailable.");
        if (enabled.GetValue(null) is not true)
            throw new InvalidOperationException("BaseLib gameplay serialization is not initialized.");

        var text = new StringBuilder();
        text.Append("Spire1Events save extension protocol v2\n");
        text.Append(typeof(NoteRunReceipt).Assembly.ManifestModule.ModuleVersionId.ToString("D")).Append('\n');
        text.Append(typeof(BaseLibMain).Assembly.ManifestModule.ModuleVersionId.ToString("D")).Append('\n');
        Append<CardModel, SerializableCard>(text);
        Append<RelicModel, SerializableRelic>(text);
        Append<PotionModel, SerializablePotion>(text);
        Append<EnchantmentModel, SerializableEnchantment>(text);
        Append<Player, SerializablePlayer>(text);
        Append<Reward, SerializableReward>(text);
        Append<IRunState, SerializableRun>(text);
        AppendMappings(text);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static void Append<TModel, TSave>(StringBuilder text) where TSave : class
    {
        text.Append(typeof(TModel).FullName).Append('|').Append(typeof(TSave).FullName).Append('\n');
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in ExtendedSaveHandlers<TModel, TSave>.RegisteredSaves)
        {
            if (!seen.Add(entry.Id))
                throw new InvalidOperationException("Duplicate BaseLib extension ID: " + entry.Id);
            text.Append(entry.Id.Length).Append(':').Append(entry.Id).Append('\n');
            AppendDelegate(text, entry.Getter);
            AppendDelegate(text, entry.Setter);
            AppendDelegate(text, entry.Serializer);
            AppendDelegate(text, entry.Deserializer);
        }
    }

    private static void AppendMappings(StringBuilder text)
    {
        text.Append("model-map\n");
        AppendMap(text, ModelIdSerializationCache.CategoryIdBitSize, ModelIdSerializationCache.MaxCategoryId,
            ModelIdSerializationCache.GetCategoryForNetId);
        AppendMap(text, ModelIdSerializationCache.EntryIdBitSize, ModelIdSerializationCache.MaxEntryId,
            ModelIdSerializationCache.GetEntryForNetId);
        AppendMap(text, ModelIdSerializationCache.EpochIdBitSize, ModelIdSerializationCache.MaxEpochId,
            ModelIdSerializationCache.GetEpochIdForNetId);
        AppendMap(text, ModelIdSerializationCache.PropertyIdBitSize, ModelIdSerializationCache.MaxPropertyId,
            ModelIdSerializationCache.GetPropertyNameForNetId);

        text.Append("messages\n");
        for (int id = 0; id < 256; id++)
            if (MessageTypes.TryGetMessageType(id, out Type? type))
            {
                if (type == null)
                    throw new InvalidOperationException("A registered message has no type.");
                text.Append(id).Append(':');
                AppendType(text, type);
            }
        object cache = typeof(MessageTypes).GetField("_cache", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null)
            ?? throw new InvalidOperationException("The native message type cache is unavailable.");
        var nativeForward = cache.GetType().GetField("_typeToId", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(cache)
            as Dictionary<Type, int> ?? throw new InvalidOperationException("The native message type map is unavailable.");
        var entries = new List<KeyValuePair<Type, int>>(nativeForward);
        entries.Sort((a, b) =>
        {
            int comparison = a.Value.CompareTo(b.Value);
            return comparison != 0 ? comparison : string.CompareOrdinal(a.Key.AssemblyQualifiedName, b.Key.AssemblyQualifiedName);
        });
        text.Append("message-encoders\n");
        foreach (var pair in entries)
        {
            if (pair.Value is < 0 or > 255 || !MessageTypes.TryGetMessageType(pair.Value, out Type? mapped) || mapped != pair.Key)
                throw new InvalidOperationException("The native message maps do not agree.");
            text.Append(pair.Value).Append(':');
            AppendType(text, pair.Key);
        }
        if (CustomMessageWrapper.WrapperMessageId == 0 ||
            MessageTypes.TypeToId<CustomMessageWrapper>() != CustomMessageWrapper.WrapperMessageId ||
            !MessageTypes.TryGetMessageType(CustomMessageWrapper.WrapperMessageId, out Type? wrapper) ||
            wrapper != typeof(CustomMessageWrapper))
            throw new InvalidOperationException("The BaseLib custom message wrapper is not initialized.");

        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var forward = typeof(CustomMessageWrapper).GetField("CustomMessageToId", flags)?.GetValue(null)
            as Dictionary<Type, int> ?? throw new InvalidOperationException("The custom message type map is unavailable.");
        var reverse = typeof(CustomMessageWrapper).GetField("IdToCustomMessage", flags)?.GetValue(null)
            as Dictionary<int, Type> ?? throw new InvalidOperationException("The custom message ID map is unavailable.");
        if (forward.Count != reverse.Count || forward.Count != CustomMessageWrapper.CustomMessages.Count)
            throw new InvalidOperationException("The custom message maps are incomplete.");
        text.Append("custom-messages\n");
        foreach (Type type in CustomMessageWrapper.CustomMessages)
        {
            if (!forward.TryGetValue(type, out int id) || !reverse.TryGetValue(id, out Type? mapped) || mapped != type)
                throw new InvalidOperationException("The custom message maps do not agree.");
            text.Append(id).Append(':');
            AppendType(text, type);
        }
        if (!forward.ContainsKey(typeof(NoteCommitAcknowledgement)) || !forward.ContainsKey(typeof(NoteChoiceMessage)) ||
            !forward.ContainsKey(typeof(NoteRecoveryRequest)) || !forward.ContainsKey(typeof(NoteOptionMessage)) ||
            !forward.ContainsKey(typeof(NoteCommitNotice)) || !forward.ContainsKey(typeof(NoteOwnerResolution)))
            throw new InvalidOperationException("A note protocol message is not registered.");
    }

    private static void AppendMap(StringBuilder text, int bits, int max, Func<int, string> getName)
    {
        if (bits < 0 || max < 0)
            throw new InvalidOperationException("The model serialization map is not initialized.");
        text.Append(bits).Append(':').Append(max).Append('\n');
        for (int id = 0; id <= max; id++)
            AppendString(text, getName(id));
    }

    private static void AppendType(StringBuilder text, Type type)
    {
        AppendString(text, type.AssemblyQualifiedName ?? throw new InvalidOperationException("A protocol type has no stable name."));
        text.Append(type.Module.ModuleVersionId.ToString("D")).Append('\n');
    }

    private static void AppendString(StringBuilder text, string value) =>
        text.Append(value.Length).Append(':').Append(value).Append('\n');

    private static void AppendDelegate(StringBuilder text, Delegate callback)
    {
        int remaining = 8192;
        AppendValue(text, callback, new HashSet<object>(ReferenceEqualityComparer.Instance), 0, ref remaining);
    }

    private static void AppendValue(StringBuilder text, object? value, HashSet<object> ancestors, int depth, ref int remaining)
    {
        if (depth > 32 || --remaining < 0)
            throw new InvalidOperationException("A save extension callback has excessively large or deep state.");
        if (value == null)
        {
            text.Append("null\n");
            return;
        }
        Type type = value.GetType();
        AppendType(text, type);
        if (value is string str)
        {
            if (str.Length > 65536)
                throw new InvalidOperationException("A save extension callback captures an oversized string.");
            AppendString(text, str);
            return;
        }
        if (value is Type reflectedType) { AppendType(text, reflectedType); return; }
        if (value is float single) { text.Append(BitConverter.SingleToInt32Bits(single)).Append('\n'); return; }
        if (value is double dbl) { text.Append(BitConverter.DoubleToInt64Bits(dbl)).Append('\n'); return; }
        if (type.IsEnum || type.IsPrimitive || value is decimal || value is Guid)
        {
            if (value is IntPtr || value is UIntPtr)
                throw new InvalidOperationException("A save extension callback captures an unstable pointer.");
            AppendString(text, Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
            return;
        }
        if (!type.IsValueType && !ancestors.Add(value))
            throw new InvalidOperationException("A save extension callback captures cyclic state.");
        try
        {
            if (value is Delegate callback)
            {
                Delegate[] calls = callback.GetInvocationList();
                if (calls.Length > 256)
                    throw new InvalidOperationException("A save extension callback has too many invocation targets.");
                text.Append(calls.Length).Append('\n');
                foreach (Delegate call in calls)
                {
                    MethodInfo method = call.Method;
                    text.Append(method.Module.ModuleVersionId.ToString("D")).Append(':')
                        .Append(method.MetadataToken).Append('\n');
                    AppendType(text, method.DeclaringType ?? throw new InvalidOperationException("A callback has no declaring type."));
                    AppendValue(text, call.Target, ancestors, depth + 1, ref remaining);
                }
                return;
            }
            if (value is Array array)
            {
                if (array.Rank != 1 || array.Length > 4096)
                    throw new InvalidOperationException("A save extension callback captures an unsupported array.");
                text.Append(array.Length).Append('\n');
                foreach (object? element in array)
                    AppendValue(text, element, ancestors, depth + 1, ref remaining);
                return;
            }
            if (value is System.Collections.IEnumerable)
                throw new InvalidOperationException("A save extension callback captures unsupported collection state.");
            for (Type? declaring = type; declaring != null; declaring = declaring.BaseType)
            {
                FieldInfo[] fields = declaring.GetFields(BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                Array.Sort(fields, (a, b) => string.CompareOrdinal(a.Name, b.Name));
                foreach (FieldInfo field in fields)
                {
                    AppendType(text, declaring);
                    AppendString(text, field.Name);
                    AppendValue(text, field.GetValue(value), ancestors, depth + 1, ref remaining);
                }
            }
        }
        finally
        {
            if (!type.IsValueType)
                ancestors.Remove(value);
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.CanonicalizeSave))]
    private static class LocalCanonicalization
    {
        private static void Prefix(out bool __state)
        {
            __state = RunManager.Instance.NetService == null;
            if (__state)
                _localCanonicalizationDepth++;
        }

        private static Exception? Finalizer(Exception? __exception, bool __state)
        {
            if (__state)
                _localCanonicalizationDepth--;
            return __exception;
        }
    }

    [HarmonyPatch(typeof(NetMessageBus), nameof(NetMessageBus.TryDeserializeMessage))]
    private static class GuardInboundDuringLocalCanonicalization
    {
        private static void Prefix()
        {
            if (_localCanonicalizationDepth > 0 && _frozenFingerprint == null)
                throw new InvalidOperationException("A remote packet cannot enter during local note canonicalization.");
        }
    }

    // Each of these native packet types has a BaseLib extension loop. Check before its native
    // fields are decoded, including cases where no card is present in the enclosing packet.
    [HarmonyPatch]
    private static class GuardExtendedPackets
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            Type[] types = [typeof(SerializableRelic), typeof(SerializablePotion), typeof(SerializableEnchantment),
                typeof(SerializablePlayer), typeof(SerializableReward), typeof(SerializableRun)];
            foreach (Type type in types)
            {
                yield return AccessTools.Method(type, "Serialize")
                    ?? throw new MissingMethodException(type.FullName, "Serialize");
                yield return AccessTools.Method(type, "Deserialize")
                    ?? throw new MissingMethodException(type.FullName, "Deserialize");
            }
        }

        private static void Prefix() => RequireUnchanged(markedCard: false);
    }

    [HarmonyPatch(typeof(HandshakeManager), MethodType.Constructor,
        new Type[] { typeof(IHandshakeHandler), typeof(PeerVersionInfo), typeof(PacketWriter) })]
    private static class AttachProtocolFingerprint
    {
        private static void Prefix(ref PeerVersionInfo localVersionInfo)
        {
            var mods = localVersionInfo.gameplayAffectingMods == null
                ? new List<string>() : new List<string>(localVersionInfo.gameplayAffectingMods);
            string identity = ProtocolPrefix + FreezeFingerprint();
            foreach (string mod in mods)
                if (mod.StartsWith(ProtocolPrefix, StringComparison.Ordinal))
                    throw new InvalidOperationException("The note save protocol handshake identity is duplicated.");
            mods.Add(identity);
            localVersionInfo.gameplayAffectingMods = mods;
        }
    }
}

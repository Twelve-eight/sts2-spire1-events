using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Spire1Events.Persistence;

/// <summary>
/// One profile's slot and write-ahead transaction log. The caller supplies a physical profile
/// directory; this type does not discover paths, read a run save, or decide that a run was saved.
/// All operations hold an exclusive cross-process lock. The active file is replaced only after the
/// complete new file has been flushed. A surviving temporary file is never silently discarded.
/// </summary>
public sealed class NoteSlotStore
{
    private const int CurrentFormat = 1;
    private const long MaxDocumentBytes = 8 * 1024 * 1024;
    private const int MaxCardBytes = 256 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly string _directory;
    private readonly string _active;
    private readonly string _temporary;
    private readonly string _backup;
    private readonly string _lock;

    public NoteSlotStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Path.IsPathFullyQualified(directory))
            throw new ArgumentException("The note storage directory must be an absolute physical path.", nameof(directory));
        _directory = Path.GetFullPath(directory);
        _active = Path.Combine(_directory, "note-slot.json");
        _temporary = Path.Combine(_directory, "note-slot.json.tmp");
        _backup = Path.Combine(_directory, "note-slot.json.backup");
        _lock = Path.Combine(_directory, "note-slot.lock");
    }

    /// <summary>
    /// Returns the committed card JSON; null means a truly uninitialized slot. A pending exchange,
    /// interrupted write, corrupt file, or inaccessible file throws instead of returning a default.
    /// </summary>
    public NoteSlotSnapshot ReadAvailable() => WithLock(() =>
    {
        Document document = ReadDocument();
        if (document.Pending != null)
            throw new InvalidOperationException("The note slot has an unresolved exchange.");
        return new NoteSlotSnapshot(document.SlotRevision, document.CardJson);
    });

    /// <summary>Read the unresolved transaction for recovery without making either card available.</summary>
    public NotePendingExchange? ReadPending() => WithLock(() => ReadDocument().Pending);

    /// <summary>Reserve the slot before any card-obtain hooks or deck changes are run.</summary>
    public void Reserve(NoteSlotSnapshot expected, Guid transactionId, string sourceRun,
        ulong ownerNetId, bool sourceIsMultiplayer, bool sourceIsLocal,
        string sourceBeforeSha256, int sourceProfileId, string sourcePath, int slotProfileId, ulong sourceHostNetId)
    {
        ValidateTransaction(transactionId, sourceRun);
        ValidateAuthority(ownerNetId, sourceIsMultiplayer, sourceIsLocal);
        ValidateSourceEvidence(sourceBeforeSha256, sourceProfileId, sourcePath);
        if (sourceHostNetId == 0)
            throw new InvalidDataException("The original note source host identity is missing.");
        if (slotProfileId < 0)
            throw new InvalidDataException("The note slot profile is invalid.");
        WithLock(() =>
        {
            Document document = ReadDocument();
            NotePendingExchange? existing = document.Pending;
            if (existing != null && existing.TransactionId == transactionId &&
                document.SlotRevision == checked(expected.Revision + 1) &&
                string.Equals(existing.SourceRun, sourceRun, StringComparison.Ordinal) &&
                existing.OwnerNetId == ownerNetId && existing.SourceIsMultiplayer == sourceIsMultiplayer &&
                existing.SourceIsLocal == sourceIsLocal &&
                existing.SourceBeforeSha256 == sourceBeforeSha256 && existing.SourceProfileId == sourceProfileId &&
                existing.SourcePath == sourcePath &&
                existing.SlotProfileId == slotProfileId && existing.SourceHostNetId == sourceHostNetId &&
                string.Equals(existing.PreviousCardJson, expected.CardJson, StringComparison.Ordinal) &&
                existing.OutgoingCardJson == null)
                return 0;
            if (existing != null || document.SlotRevision != expected.Revision ||
                !string.Equals(document.CardJson, expected.CardJson, StringComparison.Ordinal))
                throw new InvalidOperationException("The note slot changed before the exchange was reserved.");
            foreach (NoteCommittedExchange receipt in document.Receipts)
                if (receipt.TransactionId == transactionId)
                    throw new InvalidOperationException("The note transaction was already committed.");
            foreach (NoteAbortedExchange aborted in document.Aborted)
                if (aborted.TransactionId == transactionId)
                    throw new InvalidOperationException("The note transaction was already aborted.");
            document.Pending = new NotePendingExchange
            {
                TransactionId = transactionId,
                SourceRun = sourceRun,
                OwnerNetId = ownerNetId,
                SourceHostNetId = sourceHostNetId,
                SourceIsMultiplayer = sourceIsMultiplayer,
                SourceIsLocal = sourceIsLocal,
                SourceBeforeSha256 = sourceBeforeSha256,
                SourceProfileId = sourceProfileId,
                SourcePath = sourcePath,
                SlotProfileId = slotProfileId,
                PreviousCardJson = document.CardJson,
                OutgoingCardJson = null
            };
            document.Revision = checked(document.Revision + 1);
            document.SlotRevision = checked(document.SlotRevision + 1);
            WriteDocument(document);
            return 0;
        });
    }

    /// <summary>Record the selected outgoing card before removing it from the deck.</summary>
    public void PrepareOutgoing(Guid transactionId, string sourceRun, string outgoingCardJson)
    {
        ValidateTransaction(transactionId, sourceRun);
        ValidateCard(outgoingCardJson);
        WithLock(() =>
        {
            Document document = ReadDocument();
            NotePendingExchange pending = document.Pending
                ?? throw new InvalidOperationException("There is no reserved note exchange.");
            if (pending.TransactionId != transactionId ||
                !string.Equals(pending.SourceRun, sourceRun, StringComparison.Ordinal))
                throw new InvalidOperationException("The reservation belongs to another note exchange.");
            if (pending.OutgoingCardJson != null)
            {
                if (string.Equals(pending.OutgoingCardJson, outgoingCardJson, StringComparison.Ordinal))
                    return 0;
                throw new InvalidOperationException("The reserved note exchange has a different outgoing card.");
            }
            pending.OutgoingCardJson = outgoingCardJson;
            document.Revision = checked(document.Revision + 1);
            document.SlotRevision = checked(document.SlotRevision + 1);
            WriteDocument(document);
            return 0;
        });
    }


    /// <summary>
    /// Resolve an exchange only after the caller has established that the supplied source run is a
    /// genuinely persisted snapshot of the identified run. A present proof commits; an absent proof
    /// restores the previous slot. Never pass the current unsaved in-memory run as evidence.
    /// </summary>
    public void ResolveFromSavedSource(Guid transactionId, string sourceRun, bool proofPresent)
    {
        ValidateTransaction(transactionId, sourceRun);
        WithLock(() =>
        {
            Document document = ReadDocument();
            NotePendingExchange? pending = document.Pending;
            if (pending == null)
            {
                if (proofPresent)
                {
                    foreach (NoteCommittedExchange receipt in document.Receipts)
                        if (receipt.TransactionId == transactionId &&
                            string.Equals(receipt.SourceRun, sourceRun, StringComparison.Ordinal))
                            return 0;
                }
                else
                {
                    foreach (NoteAbortedExchange aborted in document.Aborted)
                        if (aborted.TransactionId == transactionId &&
                            string.Equals(aborted.SourceRun, sourceRun, StringComparison.Ordinal))
                            return 0;
                }
                throw new InvalidOperationException("There is no matching note exchange to resolve.");
            }
            if (pending.TransactionId != transactionId ||
                !string.Equals(pending.SourceRun, sourceRun, StringComparison.Ordinal))
                throw new InvalidOperationException("The saved source does not identify the pending note exchange.");
            if (proofPresent)
            {
                if (pending.OutgoingCardJson == null)
                    throw new InvalidOperationException("A reservation without a selected card cannot be committed.");
                document.Receipts.Add(new NoteCommittedExchange
                {
                    TransactionId = pending.TransactionId,
                    SourceRun = pending.SourceRun,
                    OwnerNetId = pending.OwnerNetId,
                    SourceHostNetId = pending.SourceHostNetId,
                    SourceIsMultiplayer = pending.SourceIsMultiplayer,
                    SourceIsLocal = pending.SourceIsLocal,
                    SourceBeforeSha256 = pending.SourceBeforeSha256,
                    SourceProfileId = pending.SourceProfileId,
                    SourcePath = pending.SourcePath,
                    SlotProfileId = pending.SlotProfileId,
                    PreviousCardJson = pending.PreviousCardJson,
                    OutgoingCardJson = pending.OutgoingCardJson
                });
                document.CardJson = pending.OutgoingCardJson;
            }
            else
            {
                document.Aborted.Add(new NoteAbortedExchange
                {
                    TransactionId = pending.TransactionId,
                    SourceRun = pending.SourceRun,
                    OwnerNetId = pending.OwnerNetId,
                    SourceHostNetId = pending.SourceHostNetId,
                    SourceIsMultiplayer = pending.SourceIsMultiplayer,
                    SourceIsLocal = pending.SourceIsLocal,
                    SourceBeforeSha256 = pending.SourceBeforeSha256,
                    SourceProfileId = pending.SourceProfileId,
                    SourcePath = pending.SourcePath,
                    SlotProfileId = pending.SlotProfileId,
                    PreviousCardJson = pending.PreviousCardJson,
                    OutgoingCardJson = pending.OutgoingCardJson
                });
            }
            RecordOwnerResolution(document, pending, proofPresent);
            document.Pending = null;
            document.Revision = checked(document.Revision + 1);
            document.SlotRevision = checked(document.SlotRevision + 1);
            WriteDocument(document);
            return 0;
        });
    }

    /// <summary>Retained receipts allow the caller to reject a rolled-back source run.</summary>
    public IReadOnlyList<NoteCommittedExchange> ReadReceipts() =>
        WithLock(() => ReadDocument().Receipts.ToArray());

    internal void RecordHostSource(Guid transactionId, string sourceRun, ulong ownerNetId,
        int sourceProfileId, string sourcePath, string sourceSha256, string sourceFingerprint, bool multiplayer, ulong sourceHostNetId)
    {
        ValidateTransaction(transactionId, sourceRun);
        ValidateAuthority(ownerNetId, multiplayer, local: true);
        ValidateSourceEvidence(sourceSha256, sourceProfileId, sourcePath);
        ValidateSha256(sourceFingerprint);
        if (sourceHostNetId == 0)
            throw new InvalidDataException("The original host source identity is missing.");
        WithLock(() =>
        {
            Document document = ReadDocument();
            foreach (NoteHostSource existing in document.HostSources)
            {
                if (existing.TransactionId != transactionId)
                    continue;
                if (existing.SourceRun != sourceRun || existing.OwnerNetId != ownerNetId ||
                    existing.SourceHostNetId != sourceHostNetId || existing.SourceProfileId != sourceProfileId ||
                    existing.SourcePath != sourcePath || existing.SourceIsMultiplayer != multiplayer ||
                    existing.SourceBeforeSha256 != sourceSha256 || existing.SourceFingerprint != sourceFingerprint)
                    throw new InvalidOperationException("The host note transaction has a different source anchor.");
                return 0;
            }
            document.HostSources.Add(new NoteHostSource
            {
                TransactionId = transactionId,
                SourceRun = sourceRun,
                OwnerNetId = ownerNetId,
                SourceHostNetId = sourceHostNetId,
                SourceProfileId = sourceProfileId,
                SourcePath = sourcePath,
                SourceIsMultiplayer = multiplayer,
                SourceBeforeSha256 = sourceSha256,
                SourceFingerprint = sourceFingerprint
            });
            document.Revision = checked(document.Revision + 1);
            WriteDocument(document);
            return 0;
        });
    }

    internal NoteHostSource? ReadHostSource(Guid transactionId, string sourceRun, ulong ownerNetId) =>
        WithLock(() => ReadDocument().HostSources.Find(source => source.TransactionId == transactionId &&
            source.SourceRun == sourceRun && source.OwnerNetId == ownerNetId));

    internal void CancelUnreservedHostSource(Guid transactionId)
    {
        WithLock(() =>
        {
            Document document = ReadDocument();
            NoteHostSource? source = document.HostSources.Find(item => item.TransactionId == transactionId);
            if (source == null || source.CancelledBeforeReservation)
                return 0;
            if (source.ReloadInputSha256 != null || source.AbortWrittenSha256 != null || source.CommitReceipt != null)
                throw new InvalidOperationException("The host note source can no longer be cancelled as unreserved.");
            source.CancelledBeforeReservation = true;
            document.Revision = checked(document.Revision + 1);
            WriteDocument(document);
            return 0;
        });
    }

    internal IReadOnlyList<NoteHostSource> ReadHostSources() => WithLock(() => ReadDocument().HostSources.ToArray());

    public IReadOnlyList<NoteResolutionOutbox> ReadPendingResolutionOutbox() =>
        WithLock(() => ReadDocument().ResolutionOutbox.FindAll(item => !item.Delivered));

    public void MarkResolutionDelivered(NoteResolutionOutbox expected)
    {
        ValidateResolution(expected);
        WithLock(() =>
        {
            Document document = ReadDocument();
            NoteResolutionOutbox? item = document.ResolutionOutbox.Find(value => value.TransactionId == expected.TransactionId);
            if (item == null || !MatchesResolution(item, expected))
                throw new InvalidOperationException("The acknowledged note resolution does not match the durable outbox.");
            if (!item.Delivered)
            {
                item.Delivered = true;
                document.Revision = checked(document.Revision + 1);
                WriteDocument(document);
            }
            return 0;
        });
    }

    public void MarkHostOwnerResolved(NoteResolutionOutbox expected, ulong localHostNetId)
    {
        ValidateResolution(expected);
        if (localHostNetId == 0 || expected.SourceHostNetId != localHostNetId)
            throw new InvalidOperationException("The note resolution belongs to another host.");
        WithLock(() =>
        {
            Document document = ReadDocument();
            NoteHostSource? source = document.HostSources.Find(value => value.TransactionId == expected.TransactionId);
            if (source == null || !MatchesResolution(source, expected) || source.CancelledBeforeReservation ||
                (expected.ProofPresent ? source.CommitReceipt == null : source.AbortWrittenSha256 == null))
                throw new InvalidOperationException("The note resolution does not match a durable host terminal.");
            if (!source.OwnerResolved)
            {
                source.OwnerResolved = true;
                document.Revision = checked(document.Revision + 1);
                WriteDocument(document);
            }
            return 0;
        });
    }

    private static void RecordOwnerResolution(Document document, NotePendingExchange pending, bool proofPresent)
    {
        var expected = new NoteResolutionOutbox
        {
            TransactionId = pending.TransactionId,
            SourceRun = pending.SourceRun,
            OwnerNetId = pending.OwnerNetId,
            SourceHostNetId = pending.SourceHostNetId,
            SourceProfileId = pending.SourceProfileId,
            SourcePath = pending.SourcePath,
            SourceBeforeSha256 = pending.SourceBeforeSha256,
            ProofPresent = proofPresent
        };
        ValidateResolution(expected);
        if (pending.SourceIsLocal)
        {
            NoteHostSource? source = document.HostSources.Find(value => value.TransactionId == pending.TransactionId);
            if (source == null || !MatchesResolution(source, expected) || source.CancelledBeforeReservation ||
                (proofPresent ? source.CommitReceipt == null : source.AbortWrittenSha256 == null))
                throw new InvalidOperationException("The local note resolution has no matching host terminal.");
            source.OwnerResolved = true;
            return;
        }
        if (document.ResolutionOutbox.Exists(item => item.TransactionId == pending.TransactionId))
            throw new InvalidOperationException("The note resolution outbox already contains this transaction.");
        document.ResolutionOutbox.Add(expected);
    }

    private static bool MatchesResolution(NoteResolutionOutbox left, NoteResolutionOutbox right) =>
        left.TransactionId == right.TransactionId && left.SourceRun == right.SourceRun &&
        left.OwnerNetId == right.OwnerNetId && left.SourceHostNetId == right.SourceHostNetId &&
        left.SourceProfileId == right.SourceProfileId && left.SourcePath == right.SourcePath &&
        left.SourceBeforeSha256 == right.SourceBeforeSha256 && left.ProofPresent == right.ProofPresent;

    private static bool MatchesResolution(NoteHostSource source, NoteResolutionOutbox expected) =>
        source.TransactionId == expected.TransactionId && source.SourceRun == expected.SourceRun &&
        source.OwnerNetId == expected.OwnerNetId && source.SourceHostNetId == expected.SourceHostNetId &&
        source.SourceProfileId == expected.SourceProfileId && source.SourcePath == expected.SourcePath &&
        source.SourceBeforeSha256 == expected.SourceBeforeSha256;

    private static void ValidateResolution(NoteResolutionOutbox resolution)
    {
        if (resolution == null || resolution.OwnerNetId == 0 || resolution.SourceHostNetId == 0)
            throw new InvalidDataException("The note resolution has no owner or original host identity.");
        ValidateTransaction(resolution.TransactionId, resolution.SourceRun);
        ValidateSourceEvidence(resolution.SourceBeforeSha256, resolution.SourceProfileId, resolution.SourcePath);
    }

    private static void RequireResolution(Dictionary<Guid, NoteResolutionOutbox> resolutions, Guid transactionId,
        string sourceRun, ulong ownerNetId, ulong sourceHostNetId, int sourceProfileId, string sourcePath,
        string sourceBeforeSha256, bool proofPresent)
    {
        if (!resolutions.Remove(transactionId, out NoteResolutionOutbox? item) || item.SourceRun != sourceRun ||
            item.OwnerNetId != ownerNetId || item.SourceHostNetId != sourceHostNetId ||
            item.SourceProfileId != sourceProfileId || item.SourcePath != sourcePath ||
            item.SourceBeforeSha256 != sourceBeforeSha256 || item.ProofPresent != proofPresent)
            throw new InvalidDataException("The note resolution outbox does not match its exchange history.");
    }

    internal void RecordHostCommits(string sourceRun, int profileId, string path, bool multiplayer,
        string writtenSha256, IReadOnlyList<NoteHostCommit> commits)
    {
        if (commits.Count == 0)
            return;
        WithLock(() =>
        {
            Document document = ReadDocument();
            if (ApplyHostCommits(document, sourceRun, profileId, path, multiplayer, writtenSha256, commits))
            {
                document.Revision = checked(document.Revision + 1);
                WriteDocument(document);
            }
            return 0;
        });
    }

    private static bool ApplyHostCommits(Document document, string sourceRun, int profileId, string path,
        bool multiplayer, string writtenSha256, IReadOnlyList<NoteHostCommit> commits)
    {
        ValidateSourceEvidence(writtenSha256, profileId, path);
        var ids = new HashSet<Guid>();
        bool changed = false;
        foreach (NoteHostCommit commit in commits)
        {
            ValidateTransaction(commit.TransactionId, sourceRun);
            ValidateHostReceipt(commit.OwnerNetId, commit.Receipt);
            if (!ids.Add(commit.TransactionId))
                throw new InvalidOperationException("A host note commit is duplicated.");
            NoteHostSource source = document.HostSources.Find(item => item.TransactionId == commit.TransactionId)
                ?? throw new InvalidOperationException("The host note source anchor is missing.");
            if (source.SourceRun != sourceRun || source.OwnerNetId != commit.OwnerNetId ||
                source.SourceProfileId != profileId || source.SourcePath != path ||
                source.SourceIsMultiplayer != multiplayer || source.AbortWrittenSha256 != null || source.CancelledBeforeReservation ||
                (source.CommitReceipt != null && source.CommitReceipt != commit.Receipt))
                throw new InvalidOperationException("The host note commit does not match its source anchor.");
            if (source.CommitReceipt == null)
            {
                source.CommitReceipt = commit.Receipt;
                source.CommitWrittenSha256 = writtenSha256;
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>Hold the profile slot lock across source-run validation and the host's load write.</summary>
    public SourceLoadGuard BeginSourceLoad()
    {
        Directory.CreateDirectory(_directory);
        var guard = new FileStream(_lock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            Document document = ReadDocument();
            return new SourceLoadGuard(this, guard, document.Revision, document.Pending, document.Receipts.ToArray(),
                document.Aborted.ToArray(), document.HostSources.ToArray());
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    public sealed class SourceLoadGuard : IDisposable
    {
        private readonly NoteSlotStore _store;
        private readonly FileStream _guard;
        private long _revision;
        private bool _disposed;
        public NotePendingExchange? Pending { get; private set; }
        public IReadOnlyList<NoteCommittedExchange> Receipts { get; }
        public IReadOnlyList<NoteAbortedExchange> Aborted { get; }
        internal IReadOnlyList<NoteHostSource> HostSources { get; private set; }

        internal SourceLoadGuard(NoteSlotStore store, FileStream guard, long revision, NotePendingExchange? pending,
            NoteCommittedExchange[] receipts, NoteAbortedExchange[] aborted, NoteHostSource[] hostSources)
        {
            _store = store;
            _guard = guard;
            _revision = revision;
            Pending = pending;
            Receipts = receipts;
            Aborted = aborted;
            HostSources = hostSources;
        }

        internal void PrepareReload(Guid transactionId, string sourceRun, string inputSha256,
            string outputSha256, string runFingerprint)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SourceLoadGuard));
            ValidateTransaction(transactionId, sourceRun);
            ValidateSha256(inputSha256);
            ValidateSha256(outputSha256);
            ValidateSha256(runFingerprint);
            Document document = _store.ReadDocument();
            NotePendingExchange pending = document.Pending
                ?? throw new InvalidOperationException("There is no reserved note exchange.");
            if (document.Revision != _revision || Pending == null || pending.TransactionId != transactionId ||
                Pending.TransactionId != transactionId || pending.SourceRun != sourceRun || !pending.SourceIsLocal ||
                (inputSha256 != pending.SourceBeforeSha256 && inputSha256 != pending.ReloadInputSha256 &&
                 inputSha256 != pending.ReloadOutputSha256) ||
                (pending.ReloadRunFingerprint != null && pending.ReloadRunFingerprint != runFingerprint))
                throw new InvalidOperationException("The verified note reload does not extend its locked source chain.");
            pending.ReloadInputSha256 = inputSha256;
            pending.ReloadOutputSha256 = outputSha256;
            pending.ReloadRunFingerprint = runFingerprint;
            document.Revision = checked(document.Revision + 1);
            document.SlotRevision = checked(document.SlotRevision + 1);
            _store.WriteDocument(document);
            _revision = document.Revision;
            Pending = pending;
        }

        internal void PrepareHostReload(IReadOnlyList<Guid> transactions, string sourceRun, int profileId,
            string path, bool multiplayer, string inputSha256, string outputSha256, string sourceFingerprint, string runFingerprint)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SourceLoadGuard));
            if (transactions.Count == 0)
                return;
            ValidateSha256(inputSha256);
            ValidateSha256(outputSha256);
            ValidateSha256(sourceFingerprint);
            ValidateSha256(runFingerprint);
            Document document = _store.ReadDocument();
            if (document.Revision != _revision)
                throw new InvalidOperationException("The locked host note sources changed during loading.");
            var ids = new HashSet<Guid>(transactions);
            if (ids.Count != transactions.Count)
                throw new InvalidOperationException("The host note reload contains duplicate transactions.");
            foreach (NoteHostSource source in document.HostSources)
            {
                if (!ids.Remove(source.TransactionId))
                    continue;
                if (source.SourceRun != sourceRun || source.SourceProfileId != profileId || source.SourcePath != path ||
                    source.SourceIsMultiplayer != multiplayer || source.CommitReceipt != null || source.CancelledBeforeReservation)
                    throw new InvalidOperationException("A host note reload does not match its source anchor.");
                if (source.AbortWrittenSha256 != null)
                {
                    string confirmed = source.ProgressConfirmedSha256 ?? source.AbortWrittenSha256;
                    bool pendingInput = inputSha256 == source.ProgressInputSha256 &&
                        (sourceFingerprint == source.ProgressInputFingerprint || runFingerprint == source.ProgressInputFingerprint);
                    bool pendingOutput = inputSha256 == source.ProgressOutputSha256 &&
                        (sourceFingerprint == source.ProgressOutputFingerprint || runFingerprint == source.ProgressOutputFingerprint);
                    if (inputSha256 != confirmed && !pendingInput && !pendingOutput)
                        throw new InvalidOperationException("The aborted note source does not extend its bounded chain.");
                    source.ProgressInputSha256 = inputSha256;
                    source.ProgressOutputSha256 = outputSha256;
                    source.ProgressInputFingerprint = sourceFingerprint;
                    source.ProgressOutputFingerprint = runFingerprint;
                }
                else
                {
                    bool original = inputSha256 == source.SourceBeforeSha256 && sourceFingerprint == source.SourceFingerprint;
                    bool checkpoint = source.ReloadRunFingerprint == runFingerprint &&
                        (inputSha256 == source.ReloadInputSha256 || inputSha256 == source.ReloadOutputSha256);
                    if (!original && !checkpoint)
                        throw new InvalidOperationException("A host note reload does not extend its source anchor.");
                    source.ReloadInputSha256 = inputSha256;
                    source.ReloadOutputSha256 = outputSha256;
                    source.ReloadRunFingerprint = runFingerprint;
                }
            }
            if (ids.Count != 0)
                throw new InvalidOperationException("A host note reload source is missing.");
            document.Revision = checked(document.Revision + 1);
            _store.WriteDocument(document);
            _revision = document.Revision;
            HostSources = document.HostSources.ToArray();
        }

        internal void ProveHostAbort(IReadOnlyList<Guid> transactions, string sourceRun, int profileId, string path,
            bool multiplayer, string outputSha256)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SourceLoadGuard));
            if (transactions.Count == 0)
                return;
            ValidateSha256(outputSha256);
            Document document = _store.ReadDocument();
            if (document.Revision != _revision)
                throw new InvalidOperationException("The locked host note sources changed during loading.");
            var ids = new HashSet<Guid>(transactions);
            if (ids.Count != transactions.Count)
                throw new InvalidOperationException("The host note abort proof contains duplicate transactions.");
            foreach (NoteHostSource source in document.HostSources)
            {
                if (!ids.Remove(source.TransactionId))
                    continue;
                if (source.SourceRun != sourceRun || source.SourceProfileId != profileId || source.SourcePath != path ||
                    source.SourceIsMultiplayer != multiplayer || source.CommitReceipt != null)
                    throw new InvalidOperationException("The host note abort proof does not match its saved reload.");
                if (source.AbortWrittenSha256 == null)
                {
                    if (source.ReloadOutputSha256 != outputSha256)
                        throw new InvalidOperationException("The first note abort does not match its saved reload.");
                    source.AbortWrittenSha256 = outputSha256;
                }
                else if (source.ProgressOutputSha256 != outputSha256)
                    throw new InvalidOperationException("The note reload does not match its bounded progress intent.");
                source.ProgressConfirmedSha256 = outputSha256;
                source.ProgressInputSha256 = null;
                source.ProgressOutputSha256 = null;
                source.ProgressInputFingerprint = null;
                source.ProgressOutputFingerprint = null;
            }
            if (ids.Count != 0)
                throw new InvalidOperationException("A host note abort source is missing.");
            document.Revision = checked(document.Revision + 1);
            _store.WriteDocument(document);
            _revision = document.Revision;
            HostSources = document.HostSources.ToArray();
        }

        internal void PrepareHostProgress(IReadOnlyList<Guid> transactions, string sourceRun, int profileId,
            string path, bool multiplayer, string inputSha256, string outputSha256, string inputFingerprint, string outputFingerprint)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SourceLoadGuard));
            if (transactions.Count == 0)
                return;
            ValidateSha256(inputSha256);
            ValidateSha256(outputSha256);
            ValidateSha256(inputFingerprint);
            ValidateSha256(outputFingerprint);
            Document document = _store.ReadDocument();
            if (document.Revision != _revision)
                throw new InvalidOperationException("The locked host note sources changed during progress preparation.");
            var ids = new HashSet<Guid>(transactions);
            if (ids.Count != transactions.Count)
                throw new InvalidOperationException("The host note progress contains duplicate transactions.");
            foreach (NoteHostSource source in document.HostSources)
            {
                if (!ids.Remove(source.TransactionId))
                    continue;
                string? confirmed = source.ProgressConfirmedSha256 ?? source.AbortWrittenSha256;
                if (source.SourceRun != sourceRun || source.SourceProfileId != profileId || source.SourcePath != path ||
                    source.SourceIsMultiplayer != multiplayer || source.AbortWrittenSha256 == null ||
                    source.CommitReceipt != null || source.CancelledBeforeReservation || confirmed != inputSha256 ||
                    (source.ProgressInputSha256 != null &&
                     (source.ProgressInputSha256 != inputSha256 || source.ProgressOutputSha256 != outputSha256 ||
                      source.ProgressInputFingerprint != inputFingerprint || source.ProgressOutputFingerprint != outputFingerprint)))
                    throw new InvalidOperationException("The host note progress does not start from its last confirmed source.");
                source.ProgressConfirmedSha256 = confirmed;
                source.ProgressInputSha256 = inputSha256;
                source.ProgressOutputSha256 = outputSha256;
                source.ProgressInputFingerprint = inputFingerprint;
                source.ProgressOutputFingerprint = outputFingerprint;
            }
            if (ids.Count != 0)
                throw new InvalidOperationException("A host note progress source is missing.");
            document.Revision = checked(document.Revision + 1);
            _store.WriteDocument(document);
            _revision = document.Revision;
            HostSources = document.HostSources.ToArray();
        }

        internal void ConfirmHostProgress(IReadOnlyList<Guid> transactions, string sourceRun, int profileId,
            string path, bool multiplayer, string outputSha256, string outputFingerprint)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SourceLoadGuard));
            if (transactions.Count == 0)
                return;
            ValidateSha256(outputSha256);
            ValidateSha256(outputFingerprint);
            Document document = _store.ReadDocument();
            if (document.Revision != _revision)
                throw new InvalidOperationException("The locked host note sources changed during progress confirmation.");
            var ids = new HashSet<Guid>(transactions);
            if (ids.Count != transactions.Count)
                throw new InvalidOperationException("The host note progress contains duplicate transactions.");
            foreach (NoteHostSource source in document.HostSources)
            {
                if (!ids.Remove(source.TransactionId))
                    continue;
                if (source.SourceRun != sourceRun || source.SourceProfileId != profileId || source.SourcePath != path ||
                    source.SourceIsMultiplayer != multiplayer || source.CancelledBeforeReservation || source.OwnerResolved ||
                    source.AbortWrittenSha256 == null || source.CommitReceipt != null ||
                    source.ProgressInputSha256 == null || source.ProgressInputFingerprint == null || source.ProgressOutputFingerprint == null ||
                    source.ProgressOutputSha256 != outputSha256 || source.ProgressOutputFingerprint != outputFingerprint)
                    throw new InvalidOperationException("The saved host note progress does not match its prepared output.");
                source.ProgressConfirmedSha256 = outputSha256;
                source.ProgressInputSha256 = null;
                source.ProgressOutputSha256 = null;
                source.ProgressInputFingerprint = null;
                source.ProgressOutputFingerprint = null;
            }
            if (ids.Count != 0)
                throw new InvalidOperationException("A host note progress source is missing.");
            document.Revision = checked(document.Revision + 1);
            _store.WriteDocument(document);
            _revision = document.Revision;
            HostSources = document.HostSources.ToArray();
        }

        internal void RecordHostCommits(string sourceRun, int profileId, string path, bool multiplayer,
            string writtenSha256, IReadOnlyList<NoteHostCommit> commits)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SourceLoadGuard));
            if (commits.Count == 0)
                return;
            Document document = _store.ReadDocument();
            if (document.Revision != _revision)
                throw new InvalidOperationException("The locked host note sources changed during loading.");
            if (ApplyHostCommits(document, sourceRun, profileId, path, multiplayer, writtenSha256, commits))
            {
                document.Revision = checked(document.Revision + 1);
                _store.WriteDocument(document);
                _revision = document.Revision;
                HostSources = document.HostSources.ToArray();
            }
        }

        internal void CommitPending(Guid transactionId, string sourceRun)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SourceLoadGuard));
            ValidateTransaction(transactionId, sourceRun);
            Document document = _store.ReadDocument();
            NotePendingExchange pending = document.Pending
                ?? throw new InvalidOperationException("There is no reserved note exchange.");
            if (document.Revision != _revision || Pending == null || pending.TransactionId != transactionId ||
                Pending.TransactionId != transactionId || pending.SourceRun != sourceRun || pending.OutgoingCardJson == null)
                throw new InvalidOperationException("The locked note exchange cannot be committed.");
            document.Receipts.Add(new NoteCommittedExchange
            {
                TransactionId = pending.TransactionId,
                SourceRun = pending.SourceRun,
                OwnerNetId = pending.OwnerNetId,
                SourceHostNetId = pending.SourceHostNetId,
                SourceIsMultiplayer = pending.SourceIsMultiplayer,
                SourceIsLocal = pending.SourceIsLocal,
                SourceBeforeSha256 = pending.SourceBeforeSha256,
                SourceProfileId = pending.SourceProfileId,
                SourcePath = pending.SourcePath,
                SlotProfileId = pending.SlotProfileId,
                PreviousCardJson = pending.PreviousCardJson,
                OutgoingCardJson = pending.OutgoingCardJson
            });
            document.CardJson = pending.OutgoingCardJson;
            RecordOwnerResolution(document, pending, proofPresent: true);
            document.Pending = null;
            document.Revision = checked(document.Revision + 1);
            document.SlotRevision = checked(document.SlotRevision + 1);
            _store.WriteDocument(document);
            _revision = document.Revision;
            Pending = null;
        }

        internal void AbortPending(Guid transactionId, string sourceRun)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SourceLoadGuard));
            ValidateTransaction(transactionId, sourceRun);
            Document document = _store.ReadDocument();
            NotePendingExchange pending = document.Pending
                ?? throw new InvalidOperationException("There is no reserved note exchange.");
            if (document.Revision != _revision || Pending == null ||
                pending.TransactionId != transactionId || Pending.TransactionId != transactionId ||
                !string.Equals(pending.SourceRun, sourceRun, StringComparison.Ordinal))
                throw new InvalidOperationException("The locked note exchange changed during source loading.");
            document.Aborted.Add(new NoteAbortedExchange
            {
                TransactionId = pending.TransactionId,
                SourceRun = pending.SourceRun,
                OwnerNetId = pending.OwnerNetId,
                SourceHostNetId = pending.SourceHostNetId,
                SourceIsMultiplayer = pending.SourceIsMultiplayer,
                SourceIsLocal = pending.SourceIsLocal,
                SourceBeforeSha256 = pending.SourceBeforeSha256,
                SourceProfileId = pending.SourceProfileId,
                SourcePath = pending.SourcePath,
                SlotProfileId = pending.SlotProfileId,
                PreviousCardJson = pending.PreviousCardJson,
                OutgoingCardJson = pending.OutgoingCardJson
            });
            RecordOwnerResolution(document, pending, proofPresent: false);
            document.Pending = null;
            document.Revision = checked(document.Revision + 1);
            document.SlotRevision = checked(document.SlotRevision + 1);
            _store.WriteDocument(document);
            _revision = document.Revision;
            Pending = null;
        }

        public void Dispose()
        {
            _disposed = true;
            _guard.Dispose();
        }
    }

    /// <summary>
    /// Recover a fully flushed but unpromoted temporary file. If an active document exists, it is
    /// authoritative and the temporary file is retained under a recovery name. If no active or
    /// backup exists, a valid first prepared transaction is promoted and remains unavailable until
    /// the source run is inspected. Invalid or ambiguous data is preserved and raises an error.
    /// </summary>
    public void RecoverInterruptedWrite()
    {
        WithLock(() =>
        {
            if (!Exists(_temporary))
                return 0;
            if (Exists(_active))
            {
                Document active = ReadFile(_active);
                bool isPartial = false;
                using (var stream = new FileStream(_temporary, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length > MaxDocumentBytes)
                        throw new InvalidDataException("The interrupted note write exceeds the storage limit.");
                    if (stream.Length == 0)
                        isPartial = true;
                    else
                    {
                        try { using (JsonDocument.Parse(stream)) { } }
                        catch (JsonException) { isPartial = true; }
                    }
                }
                if (!isPartial)
                {
                    Document interrupted = ReadFile(_temporary);
                    if (interrupted.Revision != checked(active.Revision + 1))
                        throw new InvalidDataException("The interrupted note write has an ambiguous revision.");
                }
                string retained = Path.Combine(_directory, "note-slot.recovery-" + Guid.NewGuid().ToString("N") + ".json");
                File.Move(_temporary, retained);
                return 0;
            }
            if (Exists(_backup))
                throw new InvalidDataException("The note slot is missing while its backup exists; manual recovery is required.");
            Document first = ReadFile(_temporary);
            bool firstReservation = first.Pending != null && first.SlotRevision == 1 && first.HostSources.Count == 0;
            bool firstAnchor = first.Pending == null && first.SlotRevision == 0 && first.HostSources.Count == 1 &&
                first.HostSources[0].ReloadInputSha256 == null && first.HostSources[0].AbortWrittenSha256 == null &&
                first.HostSources[0].CommitReceipt == null;
            if (first.Revision != 1 || first.CardJson != null || first.Receipts.Count != 0 ||
                first.Aborted.Count != 0 || (!firstReservation && !firstAnchor))
                throw new InvalidDataException("The interrupted note write cannot be identified as the first preparation.");
            File.Move(_temporary, _active);
            return 0;
        });
    }

    private T WithLock<T>(Func<T> operation)
    {
        Directory.CreateDirectory(_directory);
        using var guard = new FileStream(_lock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        return operation();
    }

    private Document ReadDocument()
    {
        if (Exists(_temporary))
            throw new InvalidDataException("An interrupted note write must be recovered before using the slot.");
        if (Exists(_active))
            return ReadFile(_active);
        if (Exists(_backup))
            throw new InvalidDataException("The note slot is missing while its backup exists.");
        return new Document();
    }

    private static bool Exists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static Document ReadFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length <= 0 || stream.Length > MaxDocumentBytes)
            throw new InvalidDataException("The note slot document has an invalid size.");
        var envelope = JsonSerializer.Deserialize<Envelope>(stream, JsonOptions)
            ?? throw new InvalidDataException("The note slot document is empty.");
        if (envelope.Format != CurrentFormat || envelope.Payload == null || envelope.Sha256 == null)
            throw new InvalidDataException("The note slot envelope is invalid or unsupported.");
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(envelope.Payload)));
        if (!string.Equals(digest, envelope.Sha256, StringComparison.Ordinal))
            throw new InvalidDataException("The note slot checksum does not match.");
        Document document = JsonSerializer.Deserialize<Document>(envelope.Payload, JsonOptions)
            ?? throw new InvalidDataException("The note slot payload is empty.");
        ValidateDocument(document);
        return document;
    }

    private void WriteDocument(Document document)
    {
        ValidateDocument(document);
        string payload = JsonSerializer.Serialize(document, JsonOptions);
        var envelope = new Envelope
        {
            Format = CurrentFormat,
            Payload = payload,
            Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))
        };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
        if (bytes.LongLength > MaxDocumentBytes)
            throw new InvalidDataException("The note transaction history exceeds the storage limit.");
        using (var stream = new FileStream(_temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        if (Exists(_active))
            File.Replace(_temporary, _active, _backup, ignoreMetadataErrors: false);
        else
            File.Move(_temporary, _active);
    }

    private static void ValidateDocument(Document document)
    {
        if (document.Format != CurrentFormat || document.Revision < 0 || document.SlotRevision < 0 ||
            document.SlotRevision > document.Revision || document.Receipts == null || document.Aborted == null ||
            document.HostSources == null || document.ResolutionOutbox == null)
            throw new InvalidDataException("The note slot payload is invalid or unsupported.");
        if (document.CardJson != null)
            ValidateCard(document.CardJson);
        var resolutions = new Dictionary<Guid, NoteResolutionOutbox>();
        foreach (NoteResolutionOutbox resolution in document.ResolutionOutbox)
        {
            ValidateResolution(resolution);
            if (!resolutions.TryAdd(resolution.TransactionId, resolution))
                throw new InvalidDataException("The note resolution outbox contains a duplicate transaction.");
        }
        var ids = new HashSet<Guid>();
        foreach (NoteCommittedExchange receipt in document.Receipts)
        {
            if (receipt == null)
                throw new InvalidDataException("The note receipt is null.");
            ValidateTransaction(receipt.TransactionId, receipt.SourceRun);
            ValidateAuthority(receipt.OwnerNetId, receipt.SourceIsMultiplayer, receipt.SourceIsLocal);
            ValidateSourceEvidence(receipt.SourceBeforeSha256, receipt.SourceProfileId, receipt.SourcePath);
            if (receipt.SourceHostNetId == 0)
                throw new InvalidDataException("The note receipt has no original host identity.");
            if (!receipt.SourceIsLocal)
                RequireResolution(resolutions, receipt.TransactionId, receipt.SourceRun, receipt.OwnerNetId,
                    receipt.SourceHostNetId, receipt.SourceProfileId, receipt.SourcePath, receipt.SourceBeforeSha256, true);
            if (receipt.SlotProfileId < 0) throw new InvalidDataException("The note slot profile is invalid.");
            ValidateCard(receipt.OutgoingCardJson);
            if (receipt.PreviousCardJson != null)
                ValidateCard(receipt.PreviousCardJson);
            if (!ids.Add(receipt.TransactionId))
                throw new InvalidDataException("The note receipt contains a duplicate transaction ID.");
        }
        foreach (NoteAbortedExchange aborted in document.Aborted)
        {
            if (aborted == null)
                throw new InvalidDataException("The aborted note exchange is null.");
            ValidateTransaction(aborted.TransactionId, aborted.SourceRun);
            ValidateAuthority(aborted.OwnerNetId, aborted.SourceIsMultiplayer, aborted.SourceIsLocal);
            ValidateSourceEvidence(aborted.SourceBeforeSha256, aborted.SourceProfileId, aborted.SourcePath);
            if (aborted.SourceHostNetId == 0)
                throw new InvalidDataException("The aborted note has no original host identity.");
            if (!aborted.SourceIsLocal)
                RequireResolution(resolutions, aborted.TransactionId, aborted.SourceRun, aborted.OwnerNetId,
                    aborted.SourceHostNetId, aborted.SourceProfileId, aborted.SourcePath, aborted.SourceBeforeSha256, false);
            if (aborted.SlotProfileId < 0) throw new InvalidDataException("The note slot profile is invalid.");
            if (aborted.PreviousCardJson != null)
                ValidateCard(aborted.PreviousCardJson);
            if (aborted.OutgoingCardJson != null)
                ValidateCard(aborted.OutgoingCardJson);
            if (!ids.Add(aborted.TransactionId))
                throw new InvalidDataException("The note history contains a duplicate transaction ID.");
        }
        if (resolutions.Count != 0)
            throw new InvalidDataException("The note resolution outbox contains an unrelated transaction.");
        var hostIds = new HashSet<Guid>();
        foreach (NoteHostSource source in document.HostSources)
        {
            if (source == null || !hostIds.Add(source.TransactionId))
                throw new InvalidDataException("The host note source contains a duplicate or null transaction.");
            ValidateTransaction(source.TransactionId, source.SourceRun);
            ValidateAuthority(source.OwnerNetId, source.SourceIsMultiplayer, local: true);
            ValidateSourceEvidence(source.SourceBeforeSha256, source.SourceProfileId, source.SourcePath);
            if (source.SourceHostNetId == 0)
                throw new InvalidDataException("The host note source has no original host identity.");
            ValidateSha256(source.SourceFingerprint);
            bool hasReload = source.ReloadInputSha256 != null || source.ReloadOutputSha256 != null ||
                source.ReloadRunFingerprint != null;
            if (hasReload)
            {
                if (source.ReloadInputSha256 == null || source.ReloadOutputSha256 == null || source.ReloadRunFingerprint == null)
                    throw new InvalidDataException("The host note reload intent is incomplete.");
                ValidateSha256(source.ReloadInputSha256);
                ValidateSha256(source.ReloadOutputSha256);
                ValidateSha256(source.ReloadRunFingerprint);
            }
            if (source.AbortWrittenSha256 != null)
            {
                ValidateSha256(source.AbortWrittenSha256);
                if (!hasReload)
                    throw new InvalidDataException("The host note abort proof has no reload intent.");
            }
            bool hasProgress = source.ProgressInputSha256 != null || source.ProgressOutputSha256 != null ||
                source.ProgressInputFingerprint != null || source.ProgressOutputFingerprint != null;
            if ((source.ProgressConfirmedSha256 != null || hasProgress) && source.AbortWrittenSha256 == null)
                throw new InvalidDataException("A host note progress chain has no abort proof.");
            if (source.ProgressConfirmedSha256 != null)
                ValidateSha256(source.ProgressConfirmedSha256);
            if (hasProgress)
            {
                if (source.ProgressInputSha256 == null || source.ProgressOutputSha256 == null ||
                    source.ProgressInputFingerprint == null || source.ProgressOutputFingerprint == null)
                    throw new InvalidDataException("The host note progress intent is incomplete.");
                ValidateSha256(source.ProgressInputSha256);
                ValidateSha256(source.ProgressOutputSha256);
                ValidateSha256(source.ProgressInputFingerprint);
                ValidateSha256(source.ProgressOutputFingerprint);
            }
            if ((source.CommitReceipt == null) != (source.CommitWrittenSha256 == null) ||
                (source.CommitReceipt != null && source.AbortWrittenSha256 != null))
                throw new InvalidDataException("The host note terminal proof is inconsistent.");
            if (source.CancelledBeforeReservation && (hasReload || source.AbortWrittenSha256 != null || source.CommitReceipt != null))
                throw new InvalidDataException("A cancelled host note source has transaction evidence.");
            if (source.OwnerResolved && (source.CancelledBeforeReservation ||
                (source.CommitReceipt == null && source.AbortWrittenSha256 == null)))
                throw new InvalidDataException("A resolved host note source has no terminal evidence.");
            if (source.CommitReceipt != null)
            {
                ValidateHostReceipt(source.OwnerNetId, source.CommitReceipt);
                ValidateSha256(source.CommitWrittenSha256!);
            }
        }
        if (document.Pending != null)
        {
            ValidateTransaction(document.Pending.TransactionId, document.Pending.SourceRun);
            ValidateAuthority(document.Pending.OwnerNetId, document.Pending.SourceIsMultiplayer, document.Pending.SourceIsLocal);
            ValidateSourceEvidence(document.Pending.SourceBeforeSha256, document.Pending.SourceProfileId, document.Pending.SourcePath);
            if (document.Pending.SourceHostNetId == 0)
                throw new InvalidDataException("The pending note has no original host identity.");
            bool hasReload = document.Pending.ReloadInputSha256 != null || document.Pending.ReloadOutputSha256 != null ||
                document.Pending.ReloadRunFingerprint != null;
            if (hasReload)
            {
                if (!document.Pending.SourceIsLocal || document.Pending.ReloadInputSha256 == null ||
                    document.Pending.ReloadOutputSha256 == null || document.Pending.ReloadRunFingerprint == null)
                    throw new InvalidDataException("The note reload intent is incomplete.");
                ValidateSha256(document.Pending.ReloadInputSha256);
                ValidateSha256(document.Pending.ReloadOutputSha256);
                ValidateSha256(document.Pending.ReloadRunFingerprint);
            }
            if (document.Pending.SlotProfileId < 0) throw new InvalidDataException("The note slot profile is invalid.");
            if (document.Pending.OutgoingCardJson != null)
                ValidateCard(document.Pending.OutgoingCardJson);
            if (!string.Equals(document.Pending.PreviousCardJson, document.CardJson, StringComparison.Ordinal) ||
                !ids.Add(document.Pending.TransactionId))
                throw new InvalidDataException("The pending note exchange does not match the committed slot.");
        }
        if (document.Revision == 0 && (document.CardJson != null || document.Pending != null || document.Receipts.Count != 0 ||
            document.Aborted.Count != 0 || document.HostSources.Count != 0 || document.ResolutionOutbox.Count != 0 || document.SlotRevision != 0))
            throw new InvalidDataException("An initialized note slot has an invalid revision.");
    }

    private static void ValidateTransaction(Guid transactionId, string sourceRun)
    {
        if (transactionId == Guid.Empty || string.IsNullOrWhiteSpace(sourceRun) || sourceRun.Length > 1024)
            throw new InvalidDataException("The note exchange has an invalid transaction or source run ID.");
    }

    private static void ValidateAuthority(ulong ownerNetId, bool multiplayer, bool local)
    {
        if (ownerNetId == 0 || (!multiplayer && !local))
            throw new InvalidDataException("The note exchange has invalid source authority.");
    }

    private static void ValidateSourceEvidence(string sha256, int profileId, string path)
    {
        if (profileId < 0 || string.IsNullOrWhiteSpace(path) || path.Length > 1024)
            throw new InvalidDataException("The note exchange has invalid source snapshot evidence.");
        ValidateSha256(sha256);
    }

    private static void ValidateSha256(string sha256)
    {
        if (sha256 == null || sha256.Length != 64)
            throw new InvalidDataException("The note source snapshot digest is invalid.");
        foreach (char c in sha256)
            if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F')))
                throw new InvalidDataException("The note source snapshot digest is invalid.");
    }

    private static void ValidateHostReceipt(ulong ownerNetId, string receipt)
    {
        string prefix = ownerNetId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":";
        if (!receipt.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException("The host note receipt has a different owner.");
        ValidateSha256(receipt[prefix.Length..]);
    }

    private static void ValidateCard(string cardJson)
    {
        if (string.IsNullOrWhiteSpace(cardJson) || Encoding.UTF8.GetByteCount(cardJson) > MaxCardBytes)
            throw new InvalidDataException("The note card has an invalid size.");
        using JsonDocument card = JsonDocument.Parse(cardJson);
        if (card.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The note card is not a JSON object.");
    }

    private sealed class Envelope
    {
        [JsonRequired] public int Format { get; set; }
        [JsonRequired] public string? Payload { get; set; }
        [JsonRequired] public string? Sha256 { get; set; }
    }

    private sealed class Document
    {
        [JsonRequired] public int Format { get; set; } = CurrentFormat;
        [JsonRequired] public long Revision { get; set; }
        public long SlotRevision { get; set; }
        [JsonRequired] public string? CardJson { get; set; }
        [JsonRequired] public NotePendingExchange? Pending { get; set; }
        [JsonRequired] public List<NoteCommittedExchange> Receipts { get; set; } = new();
        [JsonRequired] public List<NoteAbortedExchange> Aborted { get; set; } = new();
        public List<NoteResolutionOutbox> ResolutionOutbox { get; set; } = new();
        public List<NoteHostSource> HostSources { get; set; } = new();
    }
}

public readonly record struct NoteSlotSnapshot(long Revision, string? CardJson);

public sealed class NotePendingExchange
{
    [JsonRequired] public Guid TransactionId { get; set; }
    [JsonRequired] public string SourceRun { get; set; } = "";
    [JsonRequired] public ulong OwnerNetId { get; set; }
    public ulong SourceHostNetId { get; set; }
    [JsonRequired] public bool SourceIsMultiplayer { get; set; }
    [JsonRequired] public bool SourceIsLocal { get; set; }
    [JsonRequired] public string SourceBeforeSha256 { get; set; } = "";
    [JsonRequired] public int SourceProfileId { get; set; }
    [JsonRequired] public string SourcePath { get; set; } = "";
    [JsonRequired] public int SlotProfileId { get; set; }
    [JsonRequired] public string? PreviousCardJson { get; set; }
    [JsonRequired] public string? OutgoingCardJson { get; set; }
    public string? ReloadInputSha256 { get; set; }
    public string? ReloadOutputSha256 { get; set; }
    public string? ReloadRunFingerprint { get; set; }
}

public sealed class NoteHostSource
{
    [JsonRequired] public Guid TransactionId { get; set; }
    [JsonRequired] public string SourceRun { get; set; } = "";
    [JsonRequired] public ulong OwnerNetId { get; set; }
    public ulong SourceHostNetId { get; set; }
    [JsonRequired] public int SourceProfileId { get; set; }
    [JsonRequired] public bool SourceIsMultiplayer { get; set; }
    [JsonRequired] public string SourcePath { get; set; } = "";
    [JsonRequired] public string SourceBeforeSha256 { get; set; } = "";
    [JsonRequired] public string SourceFingerprint { get; set; } = "";
    public string? ReloadInputSha256 { get; set; }
    public string? ReloadOutputSha256 { get; set; }
    public string? ReloadRunFingerprint { get; set; }
    public string? AbortWrittenSha256 { get; set; }
    public string? ProgressConfirmedSha256 { get; set; }
    public string? ProgressInputSha256 { get; set; }
    public string? ProgressOutputSha256 { get; set; }
    public string? ProgressInputFingerprint { get; set; }
    public string? ProgressOutputFingerprint { get; set; }
    public string? CommitReceipt { get; set; }
    public string? CommitWrittenSha256 { get; set; }
    public bool OwnerResolved { get; set; }
    public bool CancelledBeforeReservation { get; set; }
}

internal readonly record struct NoteHostCommit(Guid TransactionId, ulong OwnerNetId, string Receipt);

public sealed class NoteCommittedExchange
{
    [JsonRequired] public Guid TransactionId { get; set; }
    [JsonRequired] public string SourceRun { get; set; } = "";
    [JsonRequired] public ulong OwnerNetId { get; set; }
    public ulong SourceHostNetId { get; set; }
    [JsonRequired] public bool SourceIsMultiplayer { get; set; }
    [JsonRequired] public bool SourceIsLocal { get; set; }
    [JsonRequired] public string SourceBeforeSha256 { get; set; } = "";
    [JsonRequired] public int SourceProfileId { get; set; }
    [JsonRequired] public string SourcePath { get; set; } = "";
    [JsonRequired] public int SlotProfileId { get; set; }
    [JsonRequired] public string? PreviousCardJson { get; set; }
    [JsonRequired] public string OutgoingCardJson { get; set; } = "";
}

public sealed class NoteAbortedExchange
{
    [JsonRequired] public Guid TransactionId { get; set; }
    [JsonRequired] public string SourceRun { get; set; } = "";
    [JsonRequired] public ulong OwnerNetId { get; set; }
    public ulong SourceHostNetId { get; set; }
    [JsonRequired] public bool SourceIsMultiplayer { get; set; }
    [JsonRequired] public bool SourceIsLocal { get; set; }
    [JsonRequired] public string SourceBeforeSha256 { get; set; } = "";
    [JsonRequired] public int SourceProfileId { get; set; }
    [JsonRequired] public string SourcePath { get; set; } = "";
    [JsonRequired] public int SlotProfileId { get; set; }
    [JsonRequired] public string? PreviousCardJson { get; set; }
    [JsonRequired] public string? OutgoingCardJson { get; set; }
}

public sealed class NoteResolutionOutbox
{
    [JsonRequired] public Guid TransactionId { get; set; }
    [JsonRequired] public string SourceRun { get; set; } = "";
    [JsonRequired] public ulong OwnerNetId { get; set; }
    [JsonRequired] public ulong SourceHostNetId { get; set; }
    [JsonRequired] public int SourceProfileId { get; set; }
    [JsonRequired] public string SourcePath { get; set; } = "";
    [JsonRequired] public string SourceBeforeSha256 { get; set; } = "";
    [JsonRequired] public bool ProofPresent { get; set; }
    [JsonRequired] public bool Delivered { get; set; }
}

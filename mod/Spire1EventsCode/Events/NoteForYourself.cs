using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using BaseLib.Utils.Attributes;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Acts;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using MegaCrit.Sts2.Core.TestSupport;
using Spire1Events.Persistence;

namespace Spire1Events.Events;

[CustomID("SPIRE1-NOTE_FOR_YOURSELF")]
public sealed class NoteForYourself : LegacyEvent
{
    private sealed class Offer
    {
        public bool Available { get; set; }
        public Guid TransactionId { get; set; }
        public string? CardJson { get; set; }
    }

    private sealed class Prepared
    {
        public bool Available { get; set; }
        public string? CardJson { get; set; }
    }

    private sealed class SourceProof
    {
        public bool Available { get; set; }
        public string? RunId { get; set; }
        public Guid TransactionId { get; set; }
        public ulong OwnerId { get; set; }
        public ulong HostId { get; set; }
        public string? Stage { get; set; }
        public bool Multiplayer { get; set; }
        public int ProfileId { get; set; }
        public string? Path { get; set; }
        public string? Sha256 { get; set; }
    }

    private uint[] _offerChoices = null!;
    private uint[] _preparedChoices = null!;
    private uint[] _reservedChoices = null!;
    private uint[] _selectionChoices = null!;
    private uint[] _sourceProofChoices = null!;
    private Dictionary<ulong, uint[]> _sourceChecks = null!;
    private Dictionary<ulong, uint[]> _preflight = null!;
    private Dictionary<ulong, uint[]> _registration = null!;
    private Dictionary<ulong, uint[]> _obtained = null!;
    private Dictionary<ulong, uint[]> _prepared = null!;
    private Dictionary<ulong, uint[]> _finished = null!;
    private NoteSlotStore? _localStore;
    private NoteSlotSnapshot? _localSnapshot;
    private Offer? _offer;
    private CardModel? _preview;
    private NoteChoiceCodec.ParticipantGuard? _participants;

    public override ActModel[] Acts => [.. Act1, .. Act2, .. Act3];
    protected override string PortraitFile => "selfNote.jpg";

    public override bool IsAllowed(IRunState runState) =>
        runState.GameMode != GameMode.Daily && runState.AscensionLevel < 15;

    protected override Task BeforeEventStarted(bool isPreFinished)
    {
        var sync = RunManager.Instance.PlayerChoiceSynchronizer;
        _offerChoices = NoteChoiceCodec.Reserve(sync, Owner);
        _preparedChoices = NoteChoiceCodec.Reserve(sync, Owner);
        _reservedChoices = NoteChoiceCodec.Reserve(sync, Owner);
        _selectionChoices = NoteChoiceCodec.Reserve(sync, Owner);
        _sourceProofChoices = NoteChoiceCodec.Reserve(sync, NoteRunIdentity.HostPlayer(Owner.RunState));
        _sourceChecks = ReserveAll(sync);
        _preflight = ReserveAll(sync);
        _registration = ReserveAll(sync);
        _obtained = ReserveAll(sync);
        _prepared = ReserveAll(sync);
        _finished = ReserveAll(sync);
        return Task.CompletedTask;
    }

    protected override IReadOnlyList<EventOption> GenerateInitialOptions() => [Option(Continue)];

    private Dictionary<ulong, uint[]> ReserveAll(PlayerChoiceSynchronizer sync)
    {
        var result = new Dictionary<ulong, uint[]>();
        foreach (Player player in Owner.RunState.Players)
            result.Add(player.NetId, NoteChoiceCodec.Reserve(sync, player));
        return result;
    }

    private NoteChoiceCodec.ParticipantGuard Participants => _participants
        ?? throw new InvalidOperationException("The note participant watch is missing.");

    private async Task<T> WhileConnected<T>(Task<T> operation)
    {
        NoteChoiceCodec.ParticipantGuard participants = Participants;
        participants.RequireConnected();
        if (await Task.WhenAny(operation, participants.Failure) != operation)
            participants.RequireConnected();
        T result = await operation;
        participants.RequireConnected();
        return result;
    }

    private async Task<bool> Agree(Dictionary<ulong, uint[]> choices, bool localResult)
    {
        Participants.RequireConnected();
        var manager = RunManager.Instance;
        var service = manager.NetService;
        if (service.Type == NetGameType.Singleplayer)
            return localResult;
        Player local = Owner.RunState.GetPlayer(service.NetId)
            ?? throw new InvalidOperationException("The local player is not in the note source run.");
        NoteChoiceCodec.Send(manager.PlayerChoiceSynchronizer, local, choices[local.NetId], localResult ? "1" : "0");
        bool agreed = localResult;
        foreach (Player player in Owner.RunState.Players)
        {
            if (player.NetId == local.NetId)
                continue;
            string? value = await WhileConnected(NoteChoiceCodec.Receive(manager.PlayerChoiceSynchronizer, player, choices[player.NetId]));
            if (value is not ("0" or "1"))
                throw new InvalidDataException("A peer sent an invalid note transaction status.");
            agreed &= value == "1";
        }
        Participants.RequireConnected();
        return agreed;
    }

    private async Task<bool> OwnerStatus(uint[] choices, bool localResult)
    {
        Participants.RequireConnected();
        var manager = RunManager.Instance;
        if (manager.NetService.Type == NetGameType.Singleplayer)
            return localResult;
        if (LocalContext.IsMe(Owner))
        {
            NoteChoiceCodec.Send(manager.PlayerChoiceSynchronizer, Owner, choices, localResult ? "1" : "0");
            return localResult;
        }
        string? value = await WhileConnected(NoteChoiceCodec.Receive(manager.PlayerChoiceSynchronizer, Owner, choices));
        return value switch
        {
            "0" => false,
            "1" => true,
            _ => throw new InvalidDataException("The note owner sent an invalid transaction status.")
        };
    }

    private async Task Continue()
    {
        NoteChoiceCodec.ParticipantGuard? participants = null;
        try
        {
            participants = NoteChoiceCodec.WatchParticipants(Owner.RunState);
            _participants = participants;
            await ContinueCore();
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"The note offer was interrupted: {ex}");
            await AbortExchange("The note offer was interrupted.");
        }
        finally
        {
            _participants = null;
            participants?.Dispose();
        }
    }

    private async Task ContinueCore()
    {
        var sync = RunManager.Instance.PlayerChoiceSynchronizer;
        string? message;
        if (LocalContext.IsMe(Owner))
        {
            var offer = new Offer();
            try
            {
                _ = NoteRunIdentity.RequireCurrent(Owner.RunState);
                NoteRecovery.TryRecoverForRun(Owner.RunState);
                _localStore = NoteRecovery.CurrentStore();
                _localSnapshot = _localStore.ReadAvailable();
                string? cardJson = _localSnapshot.Value.CardJson;
                if (cardJson == null)
                {
                    CardModel initial = ModelDb.Card<IronWave>().ToMutable();
                    initial.Owner = Owner;
                    cardJson = NoteCardCodec.Serialize(initial);
                    initial.Owner = null!;
                }
                CardModel offered = NoteCardCodec.Deserialize(cardJson, Owner);
                offered.Owner = Owner;
                try
                {
                    cardJson = NoteCardCodec.Serialize(offered);
                }
                finally
                {
                    offered.Owner = null!;
                }
                offer.Available = true;
                offer.TransactionId = Guid.NewGuid();
                offer.CardJson = cardJson;
            }
            catch (Exception ex)
            {
                MainFile.Logger.Error($"The note slot could not be opened: {ex}");
            }
            message = JsonSerializer.Serialize(offer);
            if (Encoding.UTF8.GetByteCount(message) > NoteChoiceCodec.MaximumBytes)
                message = JsonSerializer.Serialize(new Offer());
            NoteChoiceCodec.Send(sync, Owner, _offerChoices, message);
        }
        else
        {
            message = await WhileConnected(NoteChoiceCodec.Receive(sync, Owner, _offerChoices));
        }

        bool valid = false;
        try
        {
            _offer = message == null ? null : JsonSerializer.Deserialize<Offer>(message);
            if (_offer == null || !_offer.Available || _offer.TransactionId == Guid.Empty || _offer.CardJson == null)
                throw new InvalidDataException("The note slot is unavailable.");
            _ = NoteRunIdentity.RequireCurrent(Owner.RunState);
            if ((RunManager.Instance.NetService.Type is NetGameType.Host or NetGameType.Singleplayer) &&
                !NoteRunIdentity.IsKnownSaved(Owner.RunState))
                throw new InvalidOperationException("The source run has no confirmed saved snapshot.");
            _preview = NoteCardCodec.Deserialize(_offer.CardJson, Owner);
            _preview.Owner = Owner;
            NoteWideCard.Mark(_preview);
            NotePacketGuard.RequireLossless(Owner.Deck.Cards.Append(_preview));
            valid = true;
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"The note exchange could not be prepared: {ex}");
        }
        if (!await Agree(_preflight, valid))
        {
            SetEventState(PageDescription("UNAVAILABLE"), [Option(Leave, "UNAVAILABLE")]);
            return;
        }

        string key = $"{Id.Entry}.pages.CHOOSE.options.TAKE_AND_GIVE";
        LocString title = GetOptionTitle(key) ?? throw new InvalidOperationException("The note option title is missing.");
        LocString description = GetOptionDescription(key) ?? throw new InvalidOperationException("The note option description is missing.");
        title.Add("Card", _preview!.Title);
        var take = new EventOption(this, TakeAndGive, title, description, key,
            HoverTipFactory.FromCardWithCardHoverTips(_preview));
        SetEventState(PageDescription("CHOOSE"), [take, Option(Ignore, "CHOOSE")]);
    }

    private Task Ignore()
    {
        SetEventFinished(PageDescription("DONE"));
        return Task.CompletedTask;
    }

    private Task Leave()
    {
        SetEventFinished(PageDescription("UNAVAILABLE"));
        return Task.CompletedTask;
    }

    private async Task<SourceProof?> CaptureSourceProof(Offer offer, string source)
    {
        var manager = RunManager.Instance;
        var sync = manager.PlayerChoiceSynchronizer;
        Player host = NoteRunIdentity.HostPlayer(Owner.RunState);
        bool multiplayer = manager.NetService.Type is NetGameType.Host or NetGameType.Client;
        if (manager.NetService.Type is NetGameType.Singleplayer or NetGameType.Host)
        {
            var proof = new SourceProof();
            try
            {
                proof = NoteSavedSnapshot.WithCurrentPrimaryEvidence(multiplayer, evidence =>
                {
                    if (NoteRunReceipt.GetRunId(evidence.Run)?.ToString("N") != source ||
                        !evidence.Run.Players.Any(player => player.NetId == Owner.NetId) ||
                        NoteRunReceipt.Contains(evidence.Run, offer.TransactionId) ||
                        NoteRunReceipt.Contains(Owner.RunState, offer.TransactionId))
                        throw new InvalidOperationException("The primary source snapshot belongs to another run.");
                    NoteRecovery.CurrentStore().RecordHostSource(offer.TransactionId, source, Owner.NetId,
                        evidence.ProfileId, evidence.RelativePath, evidence.Sha256,
                        NoteLoadProvenance.FingerprintSource(evidence.Run), multiplayer, host.NetId);
                    return new SourceProof
                    {
                        Available = true,
                        RunId = source,
                        TransactionId = offer.TransactionId,
                        OwnerId = Owner.NetId,
                        HostId = host.NetId,
                        Stage = "before-reservation",
                        Multiplayer = multiplayer,
                        ProfileId = evidence.ProfileId,
                        Path = evidence.RelativePath,
                        Sha256 = evidence.Sha256,
                    };
                });
            }
            catch (Exception ex)
            {
                MainFile.Logger.Error($"The note source snapshot could not be verified: {ex}");
            }
            if (multiplayer)
                NoteChoiceCodec.Send(sync, host, _sourceProofChoices, JsonSerializer.Serialize(proof));
            return proof;
        }
        string? received = await WhileConnected(NoteChoiceCodec.Receive(sync, host, _sourceProofChoices));
        return received == null ? null : JsonSerializer.Deserialize<SourceProof>(received);
    }

    private async Task TakeAndGive()
    {
        NoteChoiceCodec.ParticipantGuard? participants = null;
        Guid transactionId = _offer?.TransactionId ?? Guid.Empty;
        try
        {
            participants = NoteChoiceCodec.WatchParticipants(Owner.RunState);
            _participants = participants;
            await TakeAndGiveCore();
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"The note exchange was interrupted: {ex}");
            await AbortExchange("The note exchange was interrupted.");
        }
        finally
        {
            _participants = null;
            if (participants != null && !NoteSaveBarrier.Owns(transactionId, participants))
                participants.Dispose();
        }
    }

    private async Task TakeAndGiveCore()
    {
        Offer offer = _offer ?? throw new InvalidOperationException("The note offer was not prepared.");
        string source = NoteRunIdentity.RequireCurrent(Owner.RunState).ToString("N");
        Player host = NoteRunIdentity.HostPlayer(Owner.RunState);
        NoteSaveBarrier.Begin(offer.TransactionId, Participants);
        SourceProof? proof = await CaptureSourceProof(offer, source);
        bool validSource = proof is { Available: true } && proof.RunId == source &&
            proof.TransactionId == offer.TransactionId && proof.OwnerId == Owner.NetId && proof.HostId == host.NetId &&
            proof.Stage == "before-reservation" && proof.ProfileId >= 0 && proof.Sha256 is { Length: 64 } &&
            proof.Sha256.All(c => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F')) &&
            proof.Multiplayer == (RunManager.Instance.NetService.Type is NetGameType.Host or NetGameType.Client) &&
            proof.Path == RunSaveManager.GetRunSavePath(proof.ProfileId, proof.Multiplayer
                ? RunSaveManager.multiplayerRunSaveFileName : RunSaveManager.runSaveFileName);
        if (!await Agree(_sourceChecks, validSource))
        {
            if (RunManager.Instance.NetService.Type is NetGameType.Singleplayer or NetGameType.Host)
                NoteRecovery.CurrentStore().CancelUnreservedHostSource(offer.TransactionId);
            NoteSaveBarrier.CancelBeforeReservation(offer.TransactionId);
            SetEventState(PageDescription("UNAVAILABLE"), [Option(Leave, "UNAVAILABLE")]);
            return;
        }
        bool reserved = false;
        Participants.RequireConnected();
        if (LocalContext.IsMe(Owner))
        {
            try
            {
                (_localStore ?? throw new InvalidOperationException("The local note slot is missing."))
                    .Reserve(_localSnapshot ?? throw new InvalidOperationException("The note snapshot is missing."),
                        offer.TransactionId, source, Owner.NetId,
                        RunManager.Instance.NetService.Type is NetGameType.Host or NetGameType.Client,
                        RunManager.Instance.NetService.Type != NetGameType.Client,
                        proof!.Sha256!, proof.ProfileId, proof.Path!, SaveManager.Instance.CurrentProfileId, host.NetId);
                reserved = true;
            }
            catch (Exception ex)
            {
                MainFile.Logger.Error($"The note slot could not be reserved: {ex}");
            }
        }
        if (!await OwnerStatus(_reservedChoices, reserved))
        {
            if (RunManager.Instance.NetService.Type is NetGameType.Singleplayer or NetGameType.Host)
                NoteRecovery.CurrentStore().CancelUnreservedHostSource(offer.TransactionId);
            NoteSaveBarrier.CancelBeforeReservation(offer.TransactionId);
            SetEventState(PageDescription("UNAVAILABLE"), [Option(Leave, "UNAVAILABLE")]);
            return;
        }

        bool registered = false;
        try
        {
            NoteCommitCoordinator.Register(Owner.RunState, offer.TransactionId, Owner,
                LocalContext.IsMe(Owner) ? _localStore : null);
            registered = true;
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"The note transaction could not be registered: {ex}");
        }
        if (!await Agree(_registration, registered))
        {
            await AbortExchange("The note exchange could not be registered.");
            return;
        }

        bool obtained = false;
        try
        {
            Participants.RequireConnected();
            CardModel incoming = NoteCardCodec.Deserialize(offer.CardJson!, Owner);
            Owner.RunState.AddCard(incoming, Owner);
            NoteWideCard.Mark(incoming);
            CardPileAddResult added = await CardPileCmd.Add(incoming, PileType.Deck);
            Participants.RequireConnected();
            if (!added.success || added.cardAdded == null || !Owner.Deck.Cards.Contains(added.cardAdded))
                throw new InvalidOperationException("The note card was not added to the deck.");
            NoteWideCard.Mark(added.cardAdded);
            NotePacketGuard.RequireLossless(Owner.Deck.Cards);
            CardCmd.PreviewCardPileAdd(added, 1.2f, CardPreviewStyle.EventLayout);
            obtained = true;
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"The note card could not be obtained: {ex}");
        }
        if (!await Agree(_obtained, obtained))
        {
            await AbortExchange("The note card could not be obtained safely.");
            return;
        }

        var sync = RunManager.Instance.PlayerChoiceSynchronizer;
        string? selection;
        if (LocalContext.IsMe(Owner))
        {
            int index = -1;
            try
            {
                CardModel? card = await WhileConnected(SelectLocalCard());
                if (card != null)
                    index = Owner.Deck.Cards.ToList().IndexOf(card);
            }
            catch (Exception ex)
            {
                MainFile.Logger.Error($"The outgoing note selection failed: {ex}");
            }
            selection = index.ToString(CultureInfo.InvariantCulture);
            NoteChoiceCodec.Send(sync, Owner, _selectionChoices, selection);
        }
        else
        {
            selection = await WhileConnected(NoteChoiceCodec.Receive(sync, Owner, _selectionChoices));
        }
        if (!int.TryParse(selection, NumberStyles.None, CultureInfo.InvariantCulture, out int selectedIndex) ||
            selectedIndex < 0 || selectedIndex >= Owner.Deck.Cards.Count)
        {
            await AbortExchange("The note exchange did not select exactly one deck card.");
            return;
        }
        CardModel selected = Owner.Deck.Cards[selectedIndex];
        if (!selected.IsRemovable || LegacyCurseRules.IsProtected(selected))
        {
            await AbortExchange("The selected note card cannot be removed.");
            return;
        }
        string? preparedMessage;
        if (LocalContext.IsMe(Owner))
        {
            var prepared = new Prepared();
            Participants.RequireConnected();
            try
            {
                string cardJson = NoteCardCodec.Serialize(selected);
                (_localStore ?? throw new InvalidOperationException("The note slot is missing."))
                    .PrepareOutgoing(offer.TransactionId, source, cardJson);
                prepared.Available = true;
                prepared.CardJson = cardJson;
            }
            catch (Exception ex)
            {
                MainFile.Logger.Error($"The outgoing note card could not be saved: {ex}");
            }
            preparedMessage = JsonSerializer.Serialize(prepared);
            if (Encoding.UTF8.GetByteCount(preparedMessage) > NoteChoiceCodec.MaximumBytes)
                preparedMessage = JsonSerializer.Serialize(new Prepared());
            NoteChoiceCodec.Send(sync, Owner, _preparedChoices, preparedMessage);
        }
        else
        {
            preparedMessage = await WhileConnected(NoteChoiceCodec.Receive(sync, Owner, _preparedChoices));
        }

        bool readyToRemove = false;
        try
        {
            Prepared? prepared = preparedMessage == null ? null : JsonSerializer.Deserialize<Prepared>(preparedMessage);
            if (prepared == null || !prepared.Available || prepared.CardJson == null ||
                !JsonNode.DeepEquals(JsonNode.Parse(prepared.CardJson), JsonNode.Parse(NoteCardCodec.Serialize(selected))))
                throw new InvalidDataException("Peers disagree about the outgoing note card.");
            _ = NoteCardCodec.Deserialize(prepared.CardJson, Owner);
            readyToRemove = true;
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"The outgoing note card could not be verified: {ex}");
        }
        if (!await Agree(_prepared, readyToRemove))
        {
            await AbortExchange("The outgoing note card could not be verified.");
            return;
        }

        bool finished = false;
        try
        {
            Participants.RequireConnected();
            await CardPileCmd.RemoveFromDeck(selected);
            Participants.RequireConnected();
            if (Owner.Deck.Cards.Contains(selected))
                throw new InvalidOperationException("The outgoing note card is still in the deck.");
            NotePacketGuard.RequireLossless(Owner.Deck.Cards);
            NoteRunReceipt.Record(Owner.RunState, offer.TransactionId, Owner);
            finished = true;
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"The note exchange could not finish: {ex}");
        }
        if (!await Agree(_finished, finished))
        {
            await AbortExchange("The note exchange could not be completed safely.");
            return;
        }
        Participants.RequireConnected();
        NoteSaveBarrier.MarkReady(offer.TransactionId);
        NoteCommitCoordinator.MarkReady(Owner.RunState, offer.TransactionId);
        SetEventFinished(PageDescription("DONE"));
    }

    private async Task<CardModel?> SelectLocalCard()
    {
        List<CardModel> deck = Owner.Deck.Cards.ToList();
        List<CardModel> eligible = deck.Where(card => card.IsRemovable && !LegacyCurseRules.IsProtected(card))
            .OrderBy(card => card.Type != CardType.Curse ? deck.IndexOf(card) : -999999999).ToList();
        if (eligible.Count == 0 || Owner.Creature.IsDead)
            return null;
        CardSelectorPrefs prefs = new(L10NLookup($"{Id.Entry}.selectionScreenPrompt"), 1)
        {
            Cancelable = false,
            RequireManualConfirmation = true,
        };
        var stack = RunManager.Instance.CardSelectorStack;
        ICardSelector? selector = stack.GetSelector(Owner) ?? stack.LocalSelector;
        IEnumerable<CardModel> result;
        if (selector != null)
        {
            result = await selector.GetSelectedCards(eligible, prefs.MinSelect, prefs.MaxSelect);
        }
        else
        {
            NDeckCardSelectScreen screen = NDeckCardSelectScreen.Create(eligible, prefs);
            NOverlayStack.Instance.Push(screen);
            result = await screen.CardsSelected();
        }
        CardModel[] selected = result.ToArray();
        return selected.Length == 1 && eligible.Contains(selected[0]) ? selected[0] : null;
    }

    private static Task AbortExchange(string reason) => NoteSaveBarrier.ReturnToMenu(reason);
}

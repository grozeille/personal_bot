// Règles maison (version sans +4) : +1 en couleur, +2 joker (choisit sa
// couleur), cumul même valeur uniquement, combo = 2+ cartes de même
// symbole (pas les +1/+2), passe/inverser à effet unique, donne de 8,
// pioche illimitée. Paquet Express : 96 + 4 jokers + 4 jokers +2 = 104.
namespace TabletApp.Uno;

/// <summary>Couleurs du Uno (Wild = joker, sans couleur propre).</summary>
internal enum UnoColor
{
    Red,
    Yellow,
    Green,
    Blue,
    Wild,
}

/// <summary>Rangs du Uno maison (0 à 9, pas de +4, pas de +2 couleur).</summary>
internal enum UnoRank
{
    N0 = 0,
    N1 = 1,
    N2 = 2,
    N3 = 3,
    N4 = 4,
    N5 = 5,
    N6 = 6,
    N7 = 7,
    N8 = 8,
    N9 = 9,
    Plus1,
    Skip,
    Reverse,
    Wild,
    WildPlus2,
}

/// <summary>Carte de Uno + noms français canoniques + parseur tolérant.</summary>
internal sealed record UnoCard(UnoColor Color, UnoRank Rank)
{
    public bool IsWild => Color == UnoColor.Wild;

    public bool IsNumber => Rank is >= UnoRank.N0 and <= UnoRank.N9;

    public bool IsDraw => Rank is UnoRank.Plus1 or UnoRank.WildPlus2;

    public int DrawValue => Rank switch
    {
        UnoRank.Plus1 => 1,
        UnoRank.WildPlus2 => 2,
        _ => 0,
    };

    /// <summary>Combo multi-cartes : chiffres uniquement, même nombre.</summary>
    public bool Comboable => IsNumber;

    public string ToFrench()
    {
        if (Rank == UnoRank.Wild)
        {
            return "joker";
        }
        if (Rank == UnoRank.WildPlus2)
        {
            return "+2";
        }
        string color = ColorToFrench(Color);
        return Rank switch
        {
            UnoRank.Plus1 => $"+1 {color}",
            UnoRank.Skip => $"passe ton tour {color}",
            UnoRank.Reverse => $"inverser {color}",
            _ => $"{(int)Rank} {color}",
        };
    }

    public static string ColorToFrench(UnoColor color) => color switch
    {
        UnoColor.Red => "rouge",
        UnoColor.Yellow => "jaune",
        UnoColor.Green => "vert",
        UnoColor.Blue => "bleu",
        _ => "joker",
    };

    public static bool TryParseColor(string? text, out UnoColor color)
    {
        string norm = Norm(text);
        if (norm.Contains("rouge"))
        {
            color = UnoColor.Red;
            return true;
        }
        if (norm.Contains("jaune"))
        {
            color = UnoColor.Yellow;
            return true;
        }
        if (norm.Contains("vert"))
        {
            color = UnoColor.Green;
            return true;
        }
        if (norm.Contains("bleu"))
        {
            color = UnoColor.Blue;
            return true;
        }
        // Homophones de "vert" fréquents en transcription (mots entiers :
        // "inverser" ne doit pas matcher).
        string[] words = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Contains("vers") || words.Contains("verre") || words.Contains("vair"))
        {
            color = UnoColor.Green;
            return true;
        }
        color = UnoColor.Wild;
        return false;
    }

    /// <summary>
    /// Parseur tolérant (casse, accents, espaces) : "1 vert", "+1 ROUGE",
    /// "passe ton tour bleu", "joker", "+2". Rejette les cartes
    /// inexistantes ("+2 rouge", "joker vert", couleur sans rang...).
    /// </summary>
    public static bool TryParse(string? text, out UnoCard card)
    {
        card = null!;
        string norm = Norm(text);
        if (norm.Length == 0)
        {
            return false;
        }
        bool hasColor = TryParseColor(norm, out UnoColor color);
        bool plus2 = norm.Contains("+2") || norm.Contains("plus 2") || norm.Contains("plus2");
        bool plus1 = !plus2 && (norm.Contains("+1") || norm.Contains("plus 1") || norm.Contains("plus1"));
        if (plus2)
        {
            // Le +2 est un joker : "+2 rouge" n'existe pas.
            if (hasColor)
            {
                return false;
            }
            card = new UnoCard(UnoColor.Wild, UnoRank.WildPlus2);
            return true;
        }
        if (plus1)
        {
            if (!hasColor)
            {
                return false;
            }
            card = new UnoCard(color, UnoRank.Plus1);
            return true;
        }
        if (norm.Contains("joker"))
        {
            if (hasColor)
            {
                return false;
            }
            card = new UnoCard(UnoColor.Wild, UnoRank.Wild);
            return true;
        }
        if (norm.Contains("passe") || norm.Contains("passer") || norm.Contains("skip")
            || norm.Contains("interdit"))
        {
            if (!hasColor)
            {
                return false;
            }
            card = new UnoCard(color, UnoRank.Skip);
            return true;
        }
        if (norm.Contains("invers") || norm.Contains("reverse"))
        {
            if (!hasColor)
            {
                return false;
            }
            card = new UnoCard(color, UnoRank.Reverse);
            return true;
        }
        if (TryParseDigit(norm, out int digit))
        {
            if (!hasColor)
            {
                return false;
            }
            card = new UnoCard(color, (UnoRank)digit);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Parseur tolérant pour une pile annoncée à l'oral : accepte aussi
    /// "joker bleu" ou "+2 rouge" en extrayant la couleur choisie.
    /// </summary>
    public static bool TryParseTopWithColor(string? text, out UnoCard card, out UnoColor? implicitColor)
    {
        implicitColor = null;
        if (TryParse(text, out card))
        {
            return true;
        }
        string norm = Norm(text);
        if (norm.Length == 0 || !TryParseColor(norm, out UnoColor col))
        {
            return false;
        }
        bool plus2 = norm.Contains("+2") || norm.Contains("plus 2") || norm.Contains("plus2");
        if (plus2)
        {
            card = new UnoCard(UnoColor.Wild, UnoRank.WildPlus2);
            implicitColor = col;
            return true;
        }
        if (norm.Contains("joker"))
        {
            card = new UnoCard(UnoColor.Wild, UnoRank.Wild);
            implicitColor = col;
            return true;
        }
        return false;
    }

    /// <summary>Parse "1 vert, 1 bleu" / "1 vert puis 1 bleu" (null si échec).</summary>
    public static IReadOnlyList<UnoCard>? TryParseMany(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        string[] parts = Norm(text)
            .Replace(" puis ", ",", StringComparison.Ordinal)
            .Replace(" et ", ",", StringComparison.Ordinal)
            .Split(new[] { ',', ';', '/', '|' }, StringSplitOptions.RemoveEmptyEntries);
        var cards = new List<UnoCard>();
        foreach (string part in parts)
        {
            if (!TryParse(part, out UnoCard card))
            {
                return null;
            }
            cards.Add(card);
        }
        return cards.Count == 0 ? null : cards;
    }

    private static bool TryParseDigit(string norm, out int digit)
    {
        foreach (char c in norm)
        {
            if (c is >= '0' and <= '9')
            {
                digit = c - '0';
                return true;
            }
        }
        string[] words = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] names = new[] { "zero", "un", "deux", "trois", "quatre", "cinq", "six", "sept", "huit", "neuf" };
        for (int i = 0; i < names.Length; i++)
        {
            if (words.Contains(names[i]))
            {
                digit = i;
                return true;
            }
        }
        digit = 0;
        return false;
    }

    private static string Norm(string? text) =>
        (text ?? "")
        .ToLowerInvariant()
        .Replace('é', 'e').Replace('è', 'e').Replace('ê', 'e')
        .Trim();
}

/// <summary>Résultat d'un coup (message = réponse d'outil pour le modèle).</summary>
internal sealed record UnoPlayResult(
    bool Ok,
    string Message,
    UnoCard? Top,
    UnoColor? TopColor,
    int Stack,
    bool Replay,
    bool Uno,
    bool Won,
    IReadOnlyList<UnoCard> Hand);

/// <summary>Résultat complet d'un tour joué automatiquement en C# (sans décision LLM).</summary>
internal sealed record UnoAutoTurnResult(
    bool NeedsInput,
    bool Drew,
    bool Won,
    bool Uno,
    UnoCard? Pile,
    UnoColor? PileColor,
    IReadOnlyList<UnoCard> Played,
    int HandCount,
    string SpokenLine,
    UnoCard? EffectiveTop = null,
    UnoColor? EffectiveColor = null);

/// <summary>Instantané avant le dernier tour du robot (permet uno_undo_turn).</summary>
internal sealed record UnoTurnSnapshot(
    IReadOnlyList<UnoCard> Hand,
    UnoCard? InputTop,
    UnoColor? InputColor,
    int InputStack,
    bool Started);

/// <summary>
/// Partie de Uno côté robot : donne de 8 depuis un paquet fini mélangé,
/// pioche illimitée (tirage uniforme), validation des coups (simple,
/// combo même symbole, cumul même valeur). Le dessus vient de la voix
/// ou de la photo (les joueurs humains sont physiques, seul le jeu du robot est suivi).
/// </summary>
internal sealed class UnoGame
{
    private readonly List<UnoCard> _hand = new();
    private UnoTurnSnapshot? _lastTurnSnapshot;

    public IReadOnlyList<UnoCard> Hand => _hand;

    public bool Started { get; private set; }

    /// <summary>Nombre total de joueurs (robot inclus). À 2 joueurs, passe/inverser font rejouer ; à 3+, non.</summary>
    public int PlayerCount { get; private set; } = 2;

    /// <summary>Vrai uniquement à 2 joueurs : passe ton tour et inverser donnent un tour supplémentaire.</summary>
    public bool CanReplaySpecial => PlayerCount <= 2;

    public bool CanUndo => _lastTurnSnapshot is not null;

    public void SetPlayerCount(int count) => PlayerCount = Math.Clamp(count, 2, 10);

    /// <summary>Composition complète : 4×(1×0 + 2×1..9 + 2×spéciales) + 4 jokers + 4 jokers +2 = 108.</summary>
    public static IReadOnlyList<UnoCard> FullDeck()
    {
        var deck = new List<UnoCard>(108);
        foreach (UnoColor color in new[] { UnoColor.Red, UnoColor.Yellow, UnoColor.Green, UnoColor.Blue })
        {
            deck.Add(new UnoCard(color, UnoRank.N0));
            for (UnoRank rank = UnoRank.N1; rank <= UnoRank.N9; rank++)
            {
                deck.Add(new UnoCard(color, rank));
                deck.Add(new UnoCard(color, rank));
            }
            foreach (UnoRank rank in new[] { UnoRank.Plus1, UnoRank.Skip, UnoRank.Reverse })
            {
                deck.Add(new UnoCard(color, rank));
                deck.Add(new UnoCard(color, rank));
            }
        }
        for (int i = 0; i < 4; i++)
        {
            deck.Add(new UnoCard(UnoColor.Wild, UnoRank.Wild));
            deck.Add(new UnoCard(UnoColor.Wild, UnoRank.WildPlus2));
        }
        return deck;
    }

    /// <summary>Main forcée pour les tests (self-test déterministe).</summary>
    internal void SetHandForTest(IEnumerable<UnoCard> cards, int playerCount = 2)
    {
        _hand.Clear();
        _hand.AddRange(cards);
        PlayerCount = Math.Clamp(playerCount, 2, 10);
        _lastTurnSnapshot = null;
        Started = true;
    }

    public IReadOnlyList<UnoCard> NewGame(Random rng, int? playerCount = null)
    {
        List<UnoCard> deck = FullDeck().ToList();
        for (int i = deck.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (deck[i], deck[j]) = (deck[j], deck[i]);
        }
        _hand.Clear();
        _hand.AddRange(deck.Take(8));
        PlayerCount = playerCount is { } p ? Math.Clamp(p, 2, 10) : 2;
        _lastTurnSnapshot = null;
        Started = true;
        return Hand;
    }

    /// <summary>Termine proprement la partie en cours (vide la main).</summary>
    public void Reset()
    {
        _hand.Clear();
        Started = false;
        PlayerCount = 2;
        _lastTurnSnapshot = null;
    }

    /// <summary>Annule le dernier tour du robot et restaure sa main exacte d'avant ce tour.</summary>
    public UnoTurnSnapshot? UndoLastTurn()
    {
        if (_lastTurnSnapshot is not { } snap)
        {
            return null;
        }
        _hand.Clear();
        _hand.AddRange(snap.Hand);
        Started = snap.Started;
        _lastTurnSnapshot = null;
        return snap;
    }

    public IReadOnlyList<UnoCard> Draw(int count, Random rng)
    {
        if (!Started)
        {
            throw new InvalidOperationException("Aucune partie en cours.");
        }
        IReadOnlyList<UnoCard> full = FullDeck();
        count = Math.Clamp(count, 1, 20);
        var drawn = new List<UnoCard>(count);
        for (int i = 0; i < count; i++)
        {
            UnoCard card = full[rng.Next(full.Count)];
            _hand.Add(card);
            drawn.Add(card);
        }
        return drawn;
    }

    public UnoPlayResult Play(IReadOnlyList<UnoCard> cards, UnoCard? top, int stack, UnoColor? color)
    {
        if (!Started)
        {
            return Fail("Aucune partie en cours : appelle uno_new_game.", top, color, stack);
        }
        if (cards.Count == 0)
        {
            return Fail("Aucune carte proposée.", top, color, stack);
        }
        foreach (UnoCard card in cards)
        {
            int inPlay = cards.Count(c => c == card);
            int inHand = _hand.Count(c => c == card);
            if (inPlay > inHand)
            {
                return Fail($"« {card.ToFrench()} » n'est pas en main. " +
                    $"Main : {DescribeHand()}.", top, color, stack);
            }
        }
        bool topIsDraw = top?.IsDraw == true;
        int effective = stack > 0 ? stack : (topIsDraw ? top!.DrawValue : 0);
        if (effective > 0)
        {
            return PlayStack(cards, top!, effective, color);
        }
        if (cards.Count == 1)
        {
            return PlaySingle(cards[0], top, color);
        }
        return PlayCombo(cards, top, color);
    }

    private UnoPlayResult PlayStack(IReadOnlyList<UnoCard> cards, UnoCard top, int effective, UnoColor? color)
    {
        if (!top.IsDraw)
        {
            return Fail($"Cumul de {effective} annoncé mais le dessus « {top.ToFrench()} » " +
                "n'est pas un +1/+2 : pioche avec uno_draw.", top, color, effective);
        }
        if (cards.Count != 1 || cards[0].Rank != top.Rank)
        {
            return Fail($"Dessus : « {top.ToFrench()} » ({effective} à piocher). Tu dois cumuler " +
                $"un {(top.Rank == UnoRank.Plus1 ? "+1 (n'importe quelle couleur)" : "+2")} " +
                $"ou piocher {effective} avec uno_draw.", top, color, effective);
        }
        UnoCard played = cards[0];
        _hand.Remove(played);
        int total = effective + played.DrawValue;
        UnoColor? shown = played.Color == UnoColor.Wild ? color ?? BestColor() : null;
        string note = played.Color == UnoColor.Wild && color is null
            ? $" Je choisis {UnoCard.ColorToFrench(shown!.Value)}."
            : "";
        return Done($"Tu cumules « {played.ToFrench()} » ! Total à piocher pour l'enfant : {total}." + note,
            played, shown, total, replay: false);
    }

    private UnoPlayResult PlaySingle(UnoCard card, UnoCard? top, UnoColor? color)
    {
        string? refusal = RefuseSingle(card, top, color);
        if (refusal is not null)
        {
            return Fail(refusal, top, color, 0);
        }
        _hand.Remove(card);
        UnoColor? shown = null;
        string note = "";
        if (card.IsWild)
        {
            shown = color ?? BestColor();
            note = $" Tu choisis {UnoCard.ColorToFrench(shown.Value)}.";
        }
        bool replay = CanReplaySpecial && card.Rank is UnoRank.Skip or UnoRank.Reverse;
        if (replay)
        {
            note += " L'enfant passe son tour : tu rejoues aussitôt (rappelle uno_play_cards avec dessus = ta carte).";
        }
        else if (card.Rank == UnoRank.Skip)
        {
            note += " Le joueur suivant passe son tour.";
        }
        else if (card.Rank == UnoRank.Reverse)
        {
            note += " Le sens du jeu s'inverse.";
        }
        return Done($"Tu poses « {card.ToFrench()} »." + note, card, shown, 0, replay);
    }

    private UnoPlayResult PlayCombo(IReadOnlyList<UnoCard> cards, UnoCard? top, UnoColor? color = null)
    {
        UnoRank rank = cards[0].Rank;
        if (cards.Any(c => c.Rank != rank) || !cards[0].Comboable)
        {
            return Fail("Combo refusé : 2+ cartes de même chiffre uniquement " +
                "(les spéciales se jouent une par une).", top, color, 0);
        }
        string? refusal = RefuseSingle(cards[0], top, color);
        if (refusal is not null)
        {
            return Fail("Combo refusé : " + refusal, top, color, 0);
        }
        foreach (UnoCard card in cards)
        {
            _hand.Remove(card);
        }
        UnoCard last = cards[cards.Count - 1];
        string names = string.Join(" puis ", cards.Select(c => $"« {c.ToFrench()} »"));
        return Done($"Tu poses {names} ! Le dessus est « {last.ToFrench()} ».",
            last, null, 0, replay: false);
    }

    private static string? RefuseSingle(UnoCard card, UnoCard? top, UnoColor? color)
    {
        if (top is null)
        {
            return null; // Premier coup (le robot commence) : carte libre.
        }
        if (card.IsWild)
        {
            return null; // Joker : toujours jouable.
        }
        if (top.IsWild)
        {
            if (color is null)
            {
                return "Le dessus est un joker : demande à l'enfant quelle couleur il choisit, " +
                    "puis rejoue avec color.";
            }
            return card.Color == color
                ? null
                : $"« {card.ToFrench()} » ne va pas sur joker {UnoCard.ColorToFrench(color.Value)}.";
        }
        if (card.Color == top.Color || card.Rank == top.Rank)
        {
            return null;
        }
        return $"« {card.ToFrench()} » ne va pas sur « {top.ToFrench()} » " +
            "(il faut la même couleur ou le même symbole).";
    }

    private UnoPlayResult Done(string head, UnoCard top, UnoColor? shown, int stack, bool replay)
    {
        bool uno = _hand.Count == 1;
        bool won = _hand.Count == 0;
        string tail = won
            ? " GAGNÉ, tu n'as plus de cartes !"
            : uno
                ? $" UNO ! Il te reste : {DescribeHand()}."
                : $" Il te reste {_hand.Count} cartes : {DescribeHand()}.";
        return new UnoPlayResult(true, head + tail, top, shown, stack, replay, uno, won, Hand.ToList());
    }

    private UnoPlayResult Fail(string reason, UnoCard? top, UnoColor? color, int stack)
    {
        string hint = "";
        if (Started && top is not null)
        {
            IReadOnlyList<UnoCard> playable = PlayableCards(top, color, stack);
            if (playable.Count > 0)
            {
                string list = string.Join(", ", playable.Select(c => $"« {c.ToFrench()} »"));
                hint = $" Cartes jouables sur « {top.ToFrench()} » : {list}.";
            }
            else if (!top.IsWild || color is not null)
            {
                hint = $" Aucune carte jouable sur « {top.ToFrench()} » : appelle uno_draw.";
            }
        }
        return new(false, "Coup refusé : " + reason + hint + " Rejoue une carte jouable, ou pioche avec uno_draw.",
            top, color, stack, false, false, false, Hand.ToList());
    }

    /// <summary>Cartes actuellement jouables en main sur le dessus donné.</summary>
    public IReadOnlyList<UnoCard> PlayableCards(UnoCard? top, UnoColor? color = null, int stack = 0)
    {
        if (!Started || _hand.Count == 0)
        {
            return Array.Empty<UnoCard>();
        }
        if (top is null)
        {
            return _hand.Distinct().ToList();
        }
        int effective = stack > 0 ? stack : (top.IsDraw ? top.DrawValue : 0);
        if (effective > 0)
        {
            return top.IsDraw
                ? _hand.Where(c => c.Rank == top.Rank).Distinct().ToList()
                : Array.Empty<UnoCard>();
        }
        return _hand.Where(c => RefuseSingle(c, top, color) is null).Distinct().ToList();
    }

    /// <summary>
    /// Joue automatiquement un tour complet en C# : choisit le meilleur coup
    /// (cumul +1/+2, combo de chiffres, passe/inverser chaînés, couleur optimale,
    /// ou pioche) et construit la phrase française exacte à prononcer.
    /// </summary>
    public UnoAutoTurnResult PlayAutoTurn(UnoCard? top, UnoColor? color, int stack, Random rng)
    {
        if (!Started)
        {
            NewGame(rng);
        }
        if (top is { IsWild: true } && color is null)
        {
            return new UnoAutoTurnResult(
                NeedsInput: true,
                Drew: false,
                Won: false,
                Uno: false,
                Pile: top,
                PileColor: null,
                Played: Array.Empty<UnoCard>(),
                HandCount: _hand.Count,
                SpokenLine: "Tu as posé un joker ! Quelle couleur tu choisis ?");
        }

        // Sauvegarde avant toute modification de la main pour permettre uno_undo_turn.
        _lastTurnSnapshot = new UnoTurnSnapshot(_hand.ToList(), top, color, stack, Started);

        int effectiveStack = stack > 0 ? stack : (top?.IsDraw == true ? top.DrawValue : 0);
        if (effectiveStack > 0 && top is { IsDraw: true })
        {
            UnoCard? stackCard = _hand.FirstOrDefault(c => c.Rank == top.Rank);
            if (stackCard is not null)
            {
                UnoColor? pick = stackCard.IsWild ? BestColorExcluding(stackCard) : null;
                UnoPlayResult res = Play(new[] { stackCard }, top, effectiveStack, pick);
                string line = FormatStackPlayLine(stackCard, res.TopColor, res.Stack, res.Uno, res.Won, PlayerCount, rng);
                return new UnoAutoTurnResult(
                    NeedsInput: false,
                    Drew: false,
                    Won: res.Won,
                    Uno: res.Uno,
                    Pile: top,
                    PileColor: top.IsWild ? color : null,
                    Played: new[] { stackCard },
                    HandCount: _hand.Count,
                    SpokenLine: line,
                    EffectiveTop: res.Top,
                    EffectiveColor: res.TopColor);
            }
            IReadOnlyList<UnoCard> drawnStack = Draw(effectiveStack, rng);
            string nextPrompt = PlayerCount >= 3 ? "Au suivant !" : "À toi !";
            string drawLine = drawnStack.Count == 1
                ? $"Aïe, je ne peux pas cumuler, je pioche une carte. {nextPrompt}"
                : $"Aïe, je ne peux pas cumuler, je pioche {drawnStack.Count} cartes ! {nextPrompt}";
            return new UnoAutoTurnResult(
                NeedsInput: false,
                Drew: true,
                Won: false,
                Uno: false,
                Pile: top,
                PileColor: top.IsWild ? color : null,
                Played: Array.Empty<UnoCard>(),
                HandCount: _hand.Count,
                SpokenLine: drawLine,
                EffectiveTop: top,
                EffectiveColor: top.IsWild ? color : null);
        }

        // Tour normal (ou ouverture si top == null) avec chaînage automatique des passe/inverser (uniquement à 2 joueurs).
        var allPlayed = new List<UnoCard>();
        var segments = new List<string>();
        UnoCard? currentTop = top;
        UnoColor? currentColor = color;
        bool drewAfterReplay = false;
        UnoPlayResult? lastRes = null;

        for (int chain = 0; chain < 4; chain++)
        {
            IReadOnlyList<UnoCard>? chosen = ChooseNormalMove(currentTop, currentColor);
            if (chosen is null || chosen.Count == 0)
            {
                if (allPlayed.Count == 0)
                {
                    Draw(1, rng);
                    string nextPrompt = PlayerCount >= 3 ? "Au suivant !" : "À toi !";
                    string[] drawLines =
                    {
                        $"Mince, je ne peux pas jouer, je pioche une carte. {nextPrompt}",
                        $"Aïe, rien qui va dans ma main, je pioche ! {nextPrompt}",
                        $"Oups, je dois piocher une carte. {nextPrompt}",
                    };
                    return new UnoAutoTurnResult(
                        NeedsInput: false,
                        Drew: true,
                        Won: false,
                        Uno: false,
                        Pile: top,
                        PileColor: top?.IsWild == true ? color : null,
                        Played: Array.Empty<UnoCard>(),
                        HandCount: _hand.Count,
                        SpokenLine: drawLines[rng.Next(drawLines.Length)],
                        EffectiveTop: top,
                        EffectiveColor: top?.IsWild == true ? color : null);
                }
                // Après un passe/inverser, impossible de poser une carte de suite : pioche.
                Draw(1, rng);
                drewAfterReplay = true;
                segments.Add("et je pioche une carte");
                break;
            }

            UnoCard first = chosen[0];
            // Si on joue un joker, color = couleur choisie ; sinon si la pile est un joker, color = couleur active de la pile.
            UnoColor? playColor = chosen.Count == 1 && first.IsWild
                ? BestColorExcluding(first)
                : (currentTop?.IsWild == true ? currentColor : null);
            UnoPlayResult res = Play(chosen, currentTop, 0, playColor);
            if (!res.Ok)
            {
                break;
            }
            allPlayed.AddRange(chosen);
            lastRes = res;
            segments.Add(DescribeMoveSegment(chosen, res.TopColor, chain > 0, CanReplaySpecial, rng));
            if (res.Won || !res.Replay)
            {
                break;
            }
            currentTop = res.Top;
            currentColor = res.TopColor;
        }

        if (allPlayed.Count == 0)
        {
            // Filet de sécurité : ne jamais renvoyer une phrase vide si un coup n'a pas pu s'exécuter.
            Draw(1, rng);
            string nextPrompt = PlayerCount >= 3 ? "Au suivant !" : "À toi !";
            return new UnoAutoTurnResult(
                NeedsInput: false,
                Drew: true,
                Won: false,
                Uno: false,
                Pile: top,
                PileColor: top?.IsWild == true ? color : null,
                Played: Array.Empty<UnoCard>(),
                HandCount: _hand.Count,
                SpokenLine: $"Mince, je dois piocher une carte. {nextPrompt}",
                EffectiveTop: top,
                EffectiveColor: top?.IsWild == true ? color : null);
        }

        bool won = _hand.Count == 0;
        bool uno = _hand.Count == 1;
        string spoken = AssemblePlayLine(segments, won, uno, drewAfterReplay, PlayerCount, rng);
        return new UnoAutoTurnResult(
            NeedsInput: false,
            Drew: false,
            Won: won,
            Uno: uno,
            Pile: top,
            PileColor: top?.IsWild == true ? color : null,
            Played: allPlayed,
            HandCount: _hand.Count,
            SpokenLine: spoken,
            EffectiveTop: lastRes?.Top ?? top,
            EffectiveColor: lastRes?.Top?.IsWild == true ? lastRes.TopColor : null);
    }

    private IReadOnlyList<UnoCard>? ChooseNormalMove(UnoCard? top, UnoColor? color)
    {
        IReadOnlyList<UnoCard> playable = PlayableCards(top, color, 0);
        if (playable.Count == 0)
        {
            return null;
        }

        // 1. Combo de chiffres (2+ cartes de même chiffre, en commençant par une carte compatible avec le dessus).
        IReadOnlyList<UnoCard>? bestCombo = null;
        foreach (IGrouping<UnoRank, UnoCard> grp in _hand.Where(c => c.Comboable).GroupBy(c => c.Rank))
        {
            List<UnoCard> sameRank = grp.ToList();
            if (sameRank.Count < 2)
            {
                continue;
            }
            int starterIdx = sameRank.FindIndex(c => RefuseSingle(c, top, color) is null);
            if (starterIdx < 0)
            {
                continue;
            }
            UnoCard starter = sameRank[starterIdx];
            sameRank.RemoveAt(starterIdx);
            // Termine sur la couleur la plus représentée dans le reste de la main.
            sameRank.Sort((a, b) => ColorCount(a.Color).CompareTo(ColorCount(b.Color)));
            var ordered = new List<UnoCard>(sameRank.Count + 1) { starter };
            ordered.AddRange(sameRank);
            if (bestCombo is null || ordered.Count > bestCombo.Count)
            {
                bestCombo = ordered;
            }
        }
        if (bestCombo is not null)
        {
            return bestCombo;
        }

        // 2. Passe ton tour / Inverser (permet de rejouer aussitôt).
        UnoCard? replayCard = playable
            .Where(c => c.Rank is UnoRank.Skip or UnoRank.Reverse)
            .OrderByDescending(c => ColorCount(c.Color))
            .FirstOrDefault();
        if (replayCard is not null)
        {
            return new[] { replayCard };
        }

        // 3. +1 couleur.
        UnoCard? plus1 = playable
            .Where(c => c.Rank == UnoRank.Plus1)
            .OrderByDescending(c => ColorCount(c.Color))
            .FirstOrDefault();
        if (plus1 is not null)
        {
            return new[] { plus1 };
        }

        // 4. Chiffre couleur (préfère la couleur la plus tenue en main).
        UnoCard? number = playable
            .Where(c => c.IsNumber)
            .OrderByDescending(c => ColorCount(c.Color))
            .ThenByDescending(c => (int)c.Rank)
            .FirstOrDefault();
        if (number is not null)
        {
            return new[] { number };
        }

        // 5. Joker +2 puis Joker simple.
        UnoCard wild = playable.FirstOrDefault(c => c.Rank == UnoRank.WildPlus2) ?? playable[0];
        return new[] { wild };
    }

    private int ColorCount(UnoColor color) => _hand.Count(c => c.Color == color);

    private UnoColor BestColorExcluding(UnoCard played)
    {
        UnoColor best = UnoColor.Red;
        int bestCount = -1;
        foreach (UnoColor c in new[] { UnoColor.Red, UnoColor.Yellow, UnoColor.Green, UnoColor.Blue })
        {
            int count = _hand.Count(card => card.Color == c) - (played.Color == c ? 1 : 0);
            if (count > bestCount)
            {
                best = c;
                bestCount = count;
            }
        }
        return best;
    }

    private static string DescribeMoveSegment(
        IReadOnlyList<UnoCard> cards, UnoColor? wildColor, bool isChained, bool canReplaySpecial, Random rng)
    {
        if (cards.Count > 1)
        {
            string joined = string.Join(" puis le ", cards.Select(c => c.ToFrench()));
            return isChained
                ? $"je rejoue un combo : le {joined}"
                : $"Double coup ! Je pose le {joined}";
        }
        UnoCard card = cards[0];
        string prefix = isChained ? "je rejoue et je pose" : PickPlayPrefix(rng);
        if (card.Rank == UnoRank.Wild)
        {
            string cName = UnoCard.ColorToFrench(wildColor ?? UnoColor.Blue);
            return $"{prefix} un joker et je choisis le {cName}";
        }
        if (card.Rank == UnoRank.WildPlus2)
        {
            string cName = UnoCard.ColorToFrench(wildColor ?? UnoColor.Blue);
            return $"{prefix} un +2 et je choisis le {cName} ! Tu pioches 2 cartes ou tu cumules";
        }
        if (card.Rank == UnoRank.Plus1)
        {
            return $"{prefix} le {card.ToFrench()} ! Tu pioches 1 carte ou tu cumules";
        }
        if (card.Rank == UnoRank.Skip)
        {
            return canReplaySpecial
                ? $"{prefix} {card.ToFrench()}, tu passes ton tour"
                : $"{prefix} {card.ToFrench()}, le joueur suivant passe son tour";
        }
        if (card.Rank == UnoRank.Reverse)
        {
            return canReplaySpecial
                ? $"{prefix} {card.ToFrench()}, tu passes ton tour"
                : $"{prefix} {card.ToFrench()}, on change de sens";
        }
        return $"{prefix} le {card.ToFrench()}";
    }

    private static string PickPlayPrefix(Random rng)
    {
        string[] prefixes = { "Hop, je pose", "Je pose", "Super, je joue", "À moi ! Je pose" };
        return prefixes[rng.Next(prefixes.Length)];
    }

    private static string FormatStackPlayLine(
        UnoCard card, UnoColor? wildColor, int total, bool uno, bool won, int playerCount, Random rng)
    {
        string colorNote = card.IsWild && wildColor is { } c
            ? $" et je choisis le {UnoCard.ColorToFrench(c)}"
            : "";
        string core = $"Cumul ! Je pose {card.ToFrench()}{colorNote}, ça fait {total} cartes à piocher";
        if (won)
        {
            return $"{core}… et j'ai gagné ! Bravo pour la partie, tu veux faire une revanche ?";
        }
        string nextPrompt = playerCount >= 3 ? "Au suivant !" : "À toi !";
        return uno
            ? $"{core} ! UNO, plus qu'une carte ! {nextPrompt}"
            : $"{core} ! {nextPrompt}";
    }

    private static string AssemblePlayLine(
        List<string> segments, bool won, bool uno, bool drewAfterReplay, int playerCount, Random rng)
    {
        string body = string.Join(", alors ", segments);
        if (won)
        {
            return $"{body}… et j'ai gagné ! Bravo pour la partie, tu veux faire une revanche ?";
        }
        string[] endings = playerCount >= 3
            ? new[] { "Au suivant !", "À vous !" }
            : new[] { "À toi !", "À ton tour !" };
        string tail = endings[rng.Next(endings.Length)];
        if (uno)
        {
            return $"{body} ! UNO ! Il ne me reste qu'une seule carte ! {tail}";
        }
        return drewAfterReplay ? $"{body}. {tail}" : $"{body} ! {tail}";
    }

    private string DescribeHand() =>
        _hand.Count == 0
            ? "(vide)"
            : string.Join(", ", _hand.Select(c => $"« {c.ToFrench()} »"));

    /// <summary>Couleur la plus tenue en main (choix de joker par défaut).</summary>
    private UnoColor BestColor()
    {
        UnoColor best = UnoColor.Red;
        int bestCount = -1;
        foreach (UnoColor color in new[] { UnoColor.Red, UnoColor.Yellow, UnoColor.Green, UnoColor.Blue })
        {
            int count = _hand.Count(c => c.Color == color);
            if (count > bestCount)
            {
                best = color;
                bestCount = count;
            }
        }
        return best;
    }
}

/// <summary>
/// Anti-rafale des outils Uno : le modèle Live émet parfois le même appel
/// 2-3 fois en une seconde (IDs différents, dédup par ID inefficace). Fenêtre
/// courte : les vrais tours sont espacés par la voix (plusieurs secondes).
/// Les coups refusés n'arment pas (le retry avec correction doit passer) ;
/// un coup avec rejouée (passe/inverser) autorise le coup chaîné.
/// </summary>
internal sealed class UnoRepeatGuard
{
    internal static readonly TimeSpan Window = TimeSpan.FromSeconds(5);

    private DateTime _lastDrawAt = DateTime.MinValue;
    private string _lastDrawMessage = "";
    private DateTime _lastPlayAt = DateTime.MinValue;
    private string _lastPlayTop = "";
    private bool _lastPlayReplay;
    private DateTime _lastNewGameAt = DateTime.MinValue;
    private string _lastNewGameMessage = "";

    /// <summary>Pioche rejouée à l'identique si doublon, sinon null.</summary>
    public string? CheckDraw(DateTime now) =>
        now - _lastDrawAt < Window && _lastDrawMessage.Length > 0 ? _lastDrawMessage : null;

    public void NoteDraw(DateTime now, string message)
    {
        _lastDrawAt = now;
        _lastDrawMessage = message;
    }

    /// <summary>Blocage "un seul coup par tour" si doublon, sinon null.</summary>
    public string? CheckPlay(DateTime now) =>
        now - _lastPlayAt < Window && !_lastPlayReplay && _lastPlayTop.Length > 0
            ? $"Un seul coup par tour : tu as déjà joué « {_lastPlayTop} ». Annonce-le et attends le prochain tour."
            : null;

    public void NotePlay(DateTime now, string topFrench, bool replay)
    {
        _lastPlayAt = now;
        _lastPlayTop = topFrench;
        _lastPlayReplay = replay;
    }

    public void ResetPlay()
    {
        _lastPlayAt = DateTime.MinValue;
        _lastPlayTop = "";
        _lastPlayReplay = false;
    }

    /// <summary>Main déjà distribuée si re-donne en rafale, sinon null.</summary>
    public string? CheckNewGame(DateTime now) =>
        now - _lastNewGameAt < Window && _lastNewGameMessage.Length > 0 ? _lastNewGameMessage : null;

    public void NoteNewGame(DateTime now, string message)
    {
        _lastNewGameAt = now;
        _lastNewGameMessage = message;
    }
}

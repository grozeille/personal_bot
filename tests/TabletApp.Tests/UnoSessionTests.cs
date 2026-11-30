using TabletApp.AI;
using TabletApp.UI;
using TabletApp.Uno;
using TabletApp.Tests.Support;
using Xunit;

namespace TabletApp.Tests;

public sealed class UnoSessionTests
{
    [Fact]
    public void UnoSessionTracker_KeepsPileAndResumesAfterTimeout()
    {
        var game = new UnoGame();
        game.SetHandForTest(new[]
        {
            new UnoCard(UnoColor.Green, UnoRank.N6),
            new UnoCard(UnoColor.Red, UnoRank.N2),
        });
        var tracker = new UnoSessionTracker();
        var t0 = new DateTime(2026, 11, 26, 20, 0, 0);

        UnoTableState dealt = tracker.RecordNewGame(game.Hand.Count, t0);
        Assert.Null(dealt.Pile);
        Assert.Equal(2, dealt.HandCount);

        // Le joueur annonce 6 bleu, puis le robot joue 6 vert (même s'il oublie top dans uno_play_cards).
        var sixBlue = new UnoCard(UnoColor.Blue, UnoRank.N6);
        var sixGreen = new UnoCard(UnoColor.Green, UnoRank.N6);
        tracker.RecordSetPile(sixBlue, null, game.Hand.Count, t0.AddSeconds(5));
        UnoPlayResult playRes = game.Play(new[] { sixGreen }, top: null, stack: 0, color: null);
        Assert.True(playRes.Ok);

        UnoTableState afterPlay = tracker.RecordPlay(new[] { sixGreen }, top: null, color: null, playRes, t0.AddSeconds(6));
        Assert.Equal(sixBlue, afterPlay.Pile);
        Assert.Single(afterPlay.Played);
        Assert.Equal(sixGreen, afterPlay.Played[0]);
        Assert.Equal(1, afterPlay.HandCount);

        // Reprise après 16 minutes (au-delà du timeout de 15 min) : la partie est toujours restaurable (< 30 min).
        DateTime resumeAt = t0.AddMinutes(16);
        Assert.True(tracker.CanResume(game, resumeAt));
        string? ctx = tracker.BuildResumeContext(game, resumeAt);
        Assert.NotNull(ctx);
        Assert.Contains("6 bleu", ctx);
        Assert.Contains("uno_play_turn", ctx);

        // Au-delà de 30 minutes : plus de reprise automatique.
        Assert.False(tracker.CanResume(game, t0.AddMinutes(31)));
    }

    [Fact]
    public void UnoSessionTracker_StopsResumingAfterWin()
    {
        var game = new UnoGame();
        var lastCard = new UnoCard(UnoColor.Green, UnoRank.N6);
        game.SetHandForTest(new[] { lastCard });
        var tracker = new UnoSessionTracker();
        var t0 = new DateTime(2026, 11, 26, 20, 0, 0);
        tracker.RecordNewGame(1, t0);

        UnoPlayResult winRes = game.Play(new[] { lastCard }, new UnoCard(UnoColor.Blue, UnoRank.N6), 0, null);
        Assert.True(winRes.Won);
        tracker.RecordPlay(new[] { lastCard }, new UnoCard(UnoColor.Blue, UnoRank.N6), null, winRes, t0.AddSeconds(2));

        Assert.True(tracker.GameOver);
        Assert.False(tracker.CanResume(game, t0.AddSeconds(10)));
    }

    [Fact]
    public void LiveSession_SetIdleTimeout_UpdatesTimeoutDynamically()
    {
        var session = new LiveSession(
            "", "SYS", new[] { "happy" }, new[] { "giggle" }, new[] { "nod_yes" },
            new FakeLiveSocket(), new FakeLiveMic(), new FakeLivePlayer(),
            new LiveCallbacks(_ => { }, _ => { }, _ => { }, _ => { }, _ => { }, _ => { }, _ => { }, () => { }, _ => { }),
            idleTimeout: TimeSpan.FromSeconds(60));

        Assert.Equal(TimeSpan.FromSeconds(60), session.IdleTimeout);
        session.SetIdleTimeout(UnoSessionTracker.IdleTimeout);
        Assert.Equal(TimeSpan.FromMinutes(15), session.IdleTimeout);
    }

    [Fact]
    public void RobotFaceRenderer_SetExpressionAndSetEmotion_DoNotClearUnoTableByDefault()
    {
        using var face = new RobotFaceRenderer();
        var table = new UnoTableState(
            new UnoCard(UnoColor.Blue, UnoRank.N6),
            null,
            new[] { new UnoCard(UnoColor.Green, UnoRank.N6) },
            false,
            7);
        face.UnoTable = table;

        face.SetExpression(RobotExpression.Happy);
        Assert.Same(table, face.UnoTable);

        face.SetEmotion("laugh");
        Assert.Same(table, face.UnoTable);

        face.SetExpression(RobotExpression.Tired, clearUnoTable: true);
        Assert.Null(face.UnoTable);
    }

    [Fact]
    public void UnoGame_PlayableCardsAndFailHint_SuggestRealPlayableCards()
    {
        var game = new UnoGame();
        game.SetHandForTest(new[]
        {
            new UnoCard(UnoColor.Blue, UnoRank.N3),
            new UnoCard(UnoColor.Red, UnoRank.N6),
            new UnoCard(UnoColor.Yellow, UnoRank.N9),
        });
        var top = new UnoCard(UnoColor.Blue, UnoRank.N6);

        var playable = game.PlayableCards(top);
        Assert.Equal(2, playable.Count);
        Assert.Contains(new UnoCard(UnoColor.Blue, UnoRank.N3), playable);
        Assert.Contains(new UnoCard(UnoColor.Red, UnoRank.N6), playable);

        UnoPlayResult refused = game.Play(new[] { new UnoCard(UnoColor.Green, UnoRank.N6) }, top, 0, null);
        Assert.False(refused.Ok);
        Assert.Contains("3 bleu", refused.Message);
        Assert.Contains("6 rouge", refused.Message);
    }

    [Fact]
    public async Task LiveSession_PauseAfterCurrentTurn_StopsAfterTurnCompleteWithGlowOff()
    {
        var socket = new FakeLiveSocket();
        socket.Script(
            """{"setupComplete":{}}""",
            """{"toolCall":{"functionCalls":[{"id":"u1","name":"uno_play_cards","args":{"cards":"3 bleu","top":"6 bleu"}}]}}""",
            """{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"mimeType":"audio/pcm;rate=24000","data":"QUI="}}]}}}""",
            """{"serverContent":{"turnComplete":true}}""");
        var mic = new FakeLiveMic();
        var player = new FakeLivePlayer();
        var glows = new List<VoiceGlow>();
        LiveSession? session = null;
        session = new LiveSession(
            "", "SYS", new[] { "happy" }, new[] { "giggle" }, new[] { "nod_yes" },
            socket, mic, player,
            new LiveCallbacks(
                _ => { }, _ => { }, _ => { }, _ => { }, _ => { }, _ => { },
                glow => glows.Add(glow),
                () => { }, _ => { },
                OnUnoPlay: (_, _, _, _) =>
                {
                    session!.PauseAfterCurrentTurn();
                    return "Tu poses « 3 bleu ».";
                }),
            idleTimeout: TimeSpan.FromSeconds(30));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await session.RunAsync(cts.Token);

        Assert.True(session.PausedByTool);
        Assert.Equal(VoiceGlow.None, glows.Last());
    }

    [Fact]
    public void UnoSessionTracker_ShouldKeepTableVisible_Lasts15Minutes()
    {
        var game = new UnoGame();
        game.SetHandForTest(new[] { new UnoCard(UnoColor.Blue, UnoRank.N3) });
        var tracker = new UnoSessionTracker();
        var t0 = new DateTime(2026, 11, 26, 20, 0, 0);
        tracker.RecordNewGame(1, t0);

        Assert.True(tracker.ShouldKeepTableVisible(game, t0.AddMinutes(14)));
        Assert.False(tracker.ShouldKeepTableVisible(game, t0.AddMinutes(15)));
        Assert.True(tracker.CanResume(game, t0.AddMinutes(16)));
    }

    [Fact]
    public void LiveSession_SelectGreeting_UsesUnoResumePromptWhenResumingUno()
    {
        Assert.Equal(LiveSession.GreetingPrompt, LiveSession.SelectGreeting(false, false));
        Assert.Equal(LiveSession.ResumePrompt, LiveSession.SelectGreeting(true, false));
        Assert.Equal(LiveSession.UnoResumePrompt, LiveSession.SelectGreeting(true, true));
        Assert.Equal(LiveSession.UnoResumePrompt, LiveSession.SelectGreeting(false, true));
        Assert.Contains("OK à mon tour, tu as joué quoi ?", LiveSession.UnoResumePrompt);
    }

    [Fact]
    public void UnoGame_PlayAutoTurn_PlaysComboSkipChainStackDrawAndWildCleanly()
    {
        var rng = new Random(42);

        // 1. Combo de chiffres prioritaire sur 6 bleu (pose 6 vert puis 6 rouge).
        var comboGame = new UnoGame();
        comboGame.SetHandForTest(new[]
        {
            new UnoCard(UnoColor.Green, UnoRank.N6),
            new UnoCard(UnoColor.Red, UnoRank.N6),
            new UnoCard(UnoColor.Blue, UnoRank.N2),
            new UnoCard(UnoColor.Red, UnoRank.N9),
        });
        UnoAutoTurnResult combo = comboGame.PlayAutoTurn(new UnoCard(UnoColor.Blue, UnoRank.N6), null, 0, rng);
        Assert.False(combo.NeedsInput);
        Assert.False(combo.Drew);
        Assert.Equal(2, combo.Played.Count);
        Assert.Equal(2, combo.HandCount);
        Assert.Contains("6 vert", combo.SpokenLine);
        Assert.Contains("6 rouge", combo.SpokenLine);

        // 2. Passe ton tour chaîné automatiquement avec le coup suivant.
        var skipGame = new UnoGame();
        skipGame.SetHandForTest(new[]
        {
            new UnoCard(UnoColor.Blue, UnoRank.Skip),
            new UnoCard(UnoColor.Blue, UnoRank.N8),
            new UnoCard(UnoColor.Yellow, UnoRank.N3),
        });
        UnoAutoTurnResult chained = skipGame.PlayAutoTurn(new UnoCard(UnoColor.Blue, UnoRank.N6), null, 0, rng);
        Assert.Equal(2, chained.Played.Count);
        Assert.Equal(UnoRank.Skip, chained.Played[0].Rank);
        Assert.Equal(UnoRank.N8, chained.Played[1].Rank);
        Assert.True(chained.Uno);
        Assert.Contains("UNO", chained.SpokenLine);

        // 3. Aucune carte jouable -> pioche 1 carte.
        var drawGame = new UnoGame();
        drawGame.SetHandForTest(new[] { new UnoCard(UnoColor.Yellow, UnoRank.N9) });
        UnoAutoTurnResult drew = drawGame.PlayAutoTurn(new UnoCard(UnoColor.Blue, UnoRank.N6), null, 0, rng);
        Assert.True(drew.Drew);
        Assert.Empty(drew.Played);
        Assert.Equal(2, drew.HandCount);
        Assert.Contains("pioche", drew.SpokenLine);

        // 4. Cumul +1 -> cumule si possible, sinon pioche le total.
        var stackGame = new UnoGame();
        stackGame.SetHandForTest(new[] { new UnoCard(UnoColor.Red, UnoRank.Plus1), new UnoCard(UnoColor.Green, UnoRank.N4) });
        UnoAutoTurnResult stacked = stackGame.PlayAutoTurn(new UnoCard(UnoColor.Blue, UnoRank.Plus1), null, 2, rng);
        Assert.False(stacked.Drew);
        Assert.Single(stacked.Played);
        Assert.Contains("3 cartes", stacked.SpokenLine);

        // 5. Joker sans couleur -> demande la couleur (NeedsInput = true).
        UnoAutoTurnResult askColor = stackGame.PlayAutoTurn(new UnoCard(UnoColor.Wild, UnoRank.Wild), null, 0, rng);
        Assert.True(askColor.NeedsInput);
        Assert.Contains("couleur", askColor.SpokenLine);

        // 6. TryParseTopWithColor gère "joker bleu" et "+2 rouge".
        Assert.True(UnoCard.TryParseTopWithColor("joker bleu", out UnoCard wildCard, out UnoColor? wildCol));
        Assert.Equal(UnoRank.Wild, wildCard.Rank);
        Assert.Equal(UnoColor.Blue, wildCol);
        Assert.True(UnoCard.TryParseTopWithColor("+2 rouge", out UnoCard p2Card, out UnoColor? p2Col));
        Assert.Equal(UnoRank.WildPlus2, p2Card.Rank);
        Assert.Equal(UnoColor.Red, p2Col);
    }

    [Fact]
    public void UnoGame_PlayAutoTurn_PlaysRedCardOrComboAfterOwnRedJokerWhenPlayerDraws()
    {
        var rng = new Random(1);
        var game = new UnoGame();
        game.SetHandForTest(new[]
        {
            new UnoCard(UnoColor.Wild, UnoRank.Wild),
            new UnoCard(UnoColor.Red, UnoRank.N5),
            new UnoCard(UnoColor.Blue, UnoRank.N5),
            new UnoCard(UnoColor.Red, UnoRank.N9),
        });
        var tracker = new UnoSessionTracker();
        var t0 = new DateTime(2026, 11, 27, 18, 30, 0);
        tracker.RecordNewGame(game.Hand.Count, t0);

        // Tour 1 : joueur pose 3 vert -> Patate joue son joker et choisit rouge (2 cartes rouges en main).
        UnoAutoTurnResult turn1 = game.PlayAutoTurn(new UnoCard(UnoColor.Green, UnoRank.N3), null, 0, rng);
        tracker.RecordAutoTurn(turn1, t0.AddSeconds(5));
        Assert.Single(turn1.Played);
        Assert.Equal(UnoRank.Wild, turn1.Played[0].Rank);
        Assert.Equal(UnoColor.Red, turn1.EffectiveColor);
        Assert.Equal(UnoRank.Wild, tracker.EffectiveTop!.Rank);
        Assert.Equal(UnoColor.Red, tracker.EffectiveColor);

        // Tour 2 : le joueur pioche -> on reprend sur tracker.EffectiveTop (joker rouge) -> Patate pose son combo 5 rouge + 5 bleu !
        UnoAutoTurnResult turn2 = game.PlayAutoTurn(tracker.EffectiveTop, tracker.EffectiveColor, 0, rng);
        Assert.False(turn2.Drew);
        Assert.Equal(2, turn2.Played.Count);
        Assert.Equal(UnoColor.Red, turn2.Played[0].Color);
        Assert.Equal(UnoRank.N5, turn2.Played[0].Rank);
        Assert.Contains("5 rouge", turn2.SpokenLine);

        // Et un coup simple rouge sur un joker rouge fonctionne aussi !
        var singleGame = new UnoGame();
        singleGame.SetHandForTest(new[] { new UnoCard(UnoColor.Red, UnoRank.N7), new UnoCard(UnoColor.Yellow, UnoRank.N2) });
        UnoAutoTurnResult turn3 = singleGame.PlayAutoTurn(new UnoCard(UnoColor.Wild, UnoRank.Wild), UnoColor.Red, 0, rng);
        Assert.False(turn3.Drew);
        Assert.Single(turn3.Played);
        Assert.Equal(new UnoCard(UnoColor.Red, UnoRank.N7), turn3.Played[0]);
        Assert.Contains("7 rouge", turn3.SpokenLine);
    }

    [Fact]
    public async Task LiveSession_UnoEndGameTool_ClearsUnoAndKeepsConversationRunning()
    {
        string setup = LiveProtocol.BuildSetup("SYS", new[] { "happy" }, new[] { "giggle" }, new[] { "nod_yes" });
        Assert.Contains("\"uno_end_game\"", setup);

        var game = new UnoGame();
        game.NewGame(new Random(7));
        var tracker = new UnoSessionTracker();
        var t0 = new DateTime(2026, 11, 28, 14, 0, 0);
        tracker.RecordNewGame(game.Hand.Count, t0);
        Assert.True(tracker.ShouldKeepTableVisible(game, t0.AddMinutes(1)));

        var socket = new FakeLiveSocket();
        socket.Script(
            """{"setupComplete":{}}""",
            """{"toolCall":{"functionCalls":[{"id":"u_end","name":"uno_end_game"}]}}""",
            """{"serverContent":{"outputTranscription":{"text":"OK on range le Uno !"},"turnComplete":true}}""");
        var mic = new FakeLiveMic();
        var player = new FakeLivePlayer();
        bool endCalled = false;

        var session = new LiveSession(
            "", "SYS", new[] { "happy" }, new[] { "giggle" }, new[] { "nod_yes" },
            socket, mic, player,
            new LiveCallbacks(
                _ => { }, _ => { }, _ => { }, _ => { }, _ => { }, _ => { }, _ => { }, () => { }, _ => { },
                OnUnoEndGame: () =>
                {
                    endCalled = true;
                    game.Reset();
                    tracker.Clear();
                    return "Les cartes de Uno sont rangées.";
                }),
            idleTimeout: TimeSpan.FromSeconds(30),
            endpoint: "ws://127.0.0.1:8765");

        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        DateTime deadline = DateTime.UtcNow.AddSeconds(3);
        while (!endCalled && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        Assert.True(endCalled);
        Assert.False(game.Started);
        Assert.Empty(game.Hand);
        Assert.False(tracker.CanResume(game, t0.AddMinutes(1)));
        Assert.False(tracker.ShouldKeepTableVisible(game, t0.AddMinutes(1)));
        Assert.False(session.EndedByTool);
        Assert.False(session.PausedByTool);
        Assert.Contains(socket.Sent, j => j.Contains("\"u_end\"") && j.Contains("Uno"));

        cts.Cancel();
        await run;
    }

    [Fact]
    public void UnoCard_ZeroAndAtlas_SupportedInAllColors()
    {
        var deck = UnoGame.FullDeck();
        Assert.Equal(108, deck.Count);
        Assert.Equal(4, deck.Count(c => c.Rank == UnoRank.N0));
        Assert.Equal(76, deck.Count(c => c.IsNumber));

        Assert.True(UnoCard.TryParse("0 bleu", out UnoCard zeroBlue));
        Assert.Equal(new UnoCard(UnoColor.Blue, UnoRank.N0), zeroBlue);
        Assert.Equal("0 bleu", zeroBlue.ToFrench());

        Assert.True(UnoCard.TryParse("zéro vert", out UnoCard zeroGreen));
        Assert.Equal(new UnoCard(UnoColor.Green, UnoRank.N0), zeroGreen);

        Assert.Equal(55, UnoAtlas.Regions.Count);
        foreach (UnoColor color in new[] { UnoColor.Red, UnoColor.Yellow, UnoColor.Green, UnoColor.Blue })
        {
            (var bmp, var rect) = UnoAtlas.Face(new UnoCard(color, UnoRank.N0));
            Assert.NotNull(bmp);
            Assert.True(rect.Width > 0 && rect.Height > 0);
        }
    }

    [Fact]
    public void UnoGame_ThreePlayers_DoesNotChainSkipOrReverse_AndUndoRestoresHandAndTable()
    {
        var rng = new Random(1);
        var game = new UnoGame();
        game.SetHandForTest(new[]
        {
            new UnoCard(UnoColor.Green, UnoRank.Reverse),
            new UnoCard(UnoColor.Green, UnoRank.Skip),
            new UnoCard(UnoColor.Yellow, UnoRank.Skip),
            new UnoCard(UnoColor.Yellow, UnoRank.N6),
            new UnoCard(UnoColor.Red, UnoRank.N2),
            new UnoCard(UnoColor.Blue, UnoRank.N4),
            new UnoCard(UnoColor.Red, UnoRank.N7),
        }, playerCount: 2);
        var tracker = new UnoSessionTracker();
        var t0 = new DateTime(2026, 11, 29, 19, 0, 0);
        tracker.RecordNewGame(game.Hand.Count, t0);

        // À 2 joueurs : inverse + 2 passes + 6 jaune sont chaînés (4 cartes posées -> reste 3).
        var reverseRed = new UnoCard(UnoColor.Red, UnoRank.Reverse);
        UnoAutoTurnResult twoPlayers = game.PlayAutoTurn(reverseRed, null, 0, rng);
        tracker.RecordAutoTurn(twoPlayers, t0.AddSeconds(5));
        Assert.Equal(4, twoPlayers.Played.Count);
        Assert.Equal(3, game.Hand.Count);

        // Correction à 3 joueurs + annulation : la main (7) et le plateau sont restaurés.
        game.SetPlayerCount(3);
        UnoTurnSnapshot? snap = game.UndoLastTurn();
        Assert.NotNull(snap);
        Assert.Equal(7, game.Hand.Count);
        Assert.Equal(reverseRed, snap!.InputTop);

        UnoTableState restored = tracker.RestorePreviousTurn(game.Hand.Count, t0.AddSeconds(10));
        Assert.Equal(7, restored.HandCount);
        Assert.Empty(restored.Played);
        Assert.Null(tracker.EffectiveTop);

        // Rejouer le coup à 3 joueurs : pose UNIQUEMENT inverser vert (pas de chaînage !).
        UnoAutoTurnResult threePlayers = game.PlayAutoTurn(snap.InputTop, snap.InputColor, snap.InputStack, rng);
        UnoTableState corrected = tracker.RecordAutoTurn(threePlayers, t0.AddSeconds(11));
        Assert.Single(threePlayers.Played);
        Assert.Equal(new UnoCard(UnoColor.Green, UnoRank.Reverse), threePlayers.Played[0]);
        Assert.Equal(6, game.Hand.Count);
        Assert.Equal(6, corrected.HandCount);
        Assert.Contains("on change de sens", threePlayers.SpokenLine);
        Assert.DoesNotContain("je rejoue", threePlayers.SpokenLine);
    }

    [Fact]
    public async Task LiveSession_UnoSetPlayersAndUndoTools_ParsedAndDispatched()
    {
        string setup = LiveProtocol.BuildSetup("SYS", new[] { "happy" }, new[] { "giggle" }, new[] { "nod_yes" });
        Assert.Contains("\"uno_set_players\"", setup);
        Assert.Contains("\"uno_undo_turn\"", setup);

        var socket = new FakeLiveSocket();
        socket.Script(
            """{"setupComplete":{}}""",
            """{"toolCall":{"functionCalls":[{"id":"p1","name":"uno_set_players","args":{"players":3}},{"id":"u2","name":"uno_undo_turn","args":{"players":3,"retry":true,"top":"0 bleu"}}]}}""",
            """{"serverContent":{"outputTranscription":{"text":"Corrigé !"},"turnComplete":true}}""");
        var mic = new FakeLiveMic();
        var player = new FakeLivePlayer();

        double? setPlayersArg = null;
        (double? Players, bool? Retry, string? Top, string? Color)? undoArgs = null;

        var session = new LiveSession(
            "", "SYS", new[] { "happy" }, new[] { "giggle" }, new[] { "nod_yes" },
            socket, mic, player,
            new LiveCallbacks(
                _ => { }, _ => { }, _ => { }, _ => { }, _ => { }, _ => { }, _ => { }, () => { }, _ => { },
                OnUnoSetPlayers: p =>
                {
                    setPlayersArg = p;
                    return "[SPEAK] OK 3 joueurs !";
                },
                OnUnoUndo: (p, r, t, c) =>
                {
                    undoArgs = (p, r, t, c);
                    return "[SPEAK] Coup annulé et corrigé !";
                }),
            idleTimeout: TimeSpan.FromSeconds(30),
            endpoint: "ws://127.0.0.1:8765");

        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        DateTime deadline = DateTime.UtcNow.AddSeconds(3);
        while (undoArgs is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal(3, setPlayersArg);
        Assert.NotNull(undoArgs);
        Assert.Equal(3, undoArgs!.Value.Players);
        Assert.True(undoArgs.Value.Retry);
        Assert.Equal("0 bleu", undoArgs.Value.Top);

        cts.Cancel();
        await run;
    }

    [Fact]
    public void UnoTable_WildPlus2PlayedByRobot_StoresAndDrawsChosenBorderColor()
    {
        var rng = new Random(1);
        var game = new UnoGame();
        game.SetHandForTest(new[]
        {
            new UnoCard(UnoColor.Wild, UnoRank.WildPlus2),
            new UnoCard(UnoColor.Blue, UnoRank.N3),
            new UnoCard(UnoColor.Blue, UnoRank.N7),
        });
        var tracker = new UnoSessionTracker();
        var t0 = new DateTime(2026, 11, 29, 19, 20, 0);
        tracker.RecordNewGame(game.Hand.Count, t0);

        // Sur 5 rouge, Patate n'a que son +2 joker et choisit bleu (2 cartes bleues en main).
        UnoAutoTurnResult turn = game.PlayAutoTurn(new UnoCard(UnoColor.Red, UnoRank.N5), null, 0, rng);
        UnoTableState table = tracker.RecordAutoTurn(turn, t0.AddSeconds(3));

        Assert.Single(table.Played);
        Assert.Equal(UnoRank.WildPlus2, table.Played[0].Rank);
        Assert.Equal(UnoColor.Blue, table.PlayedColor);

        // Vérifie que la bordure de la carte jouée ("moi", centrée en x=550, y=205, w=110, h=160) est bien bleue.
        using var bmp = new SkiaSharp.SKBitmap(800, 550);
        using (var canvas = new SkiaSharp.SKCanvas(bmp))
        {
            UnoTablePainter.DrawTable(canvas, 800, 550, table);
        }
        // Bord supérieur de la carte jouée : x=550, y=205 - 80 = 125.
        SkiaSharp.SKColor borderPx = bmp.GetPixel(550, 125);
        Assert.True(borderPx.Blue > 200 && borderPx.Red < 80, $"Bordure attendue bleue, reçu {borderPx}.");
    }
}

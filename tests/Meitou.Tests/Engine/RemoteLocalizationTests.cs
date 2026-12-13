using System.Numerics;
using Meitou.Content;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Ui;
using Meitou.Game;
using Meitou.Game.Effects;
using Meitou.Game.Host;
using Meitou.Game.Ui;
using Meitou.Localisation;
using Meitou.Networking;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Population;
using Meitou.Tests.Simulation;

namespace Meitou.Tests.Engine;

[CollectionDefinition("RemoteLocalisation", DisableParallelization = true)]
public sealed class RemoteLocalisationCollection;

[Collection("RemoteLocalisation")]
public sealed class RemoteLocalizationTests
{
    [Fact]
    public void LocTextValueEqualityAndValidationBoundsWork()
    {
        var a = LocText.Tr("{1}: {2}", LocText.Plain("Beep"), LocText.Tr("*Thunk*"));
        var b = LocText.Tr("{1}: {2}", LocText.Plain("Beep"), LocText.Tr("*Thunk*"));
        var c = LocText.Tr("{1}: {2}", LocText.Plain("Beep"), LocText.Tr("Failed!"));
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, c);
        Assert.Equal(new LocText(LocTextKind.Plain, "x", null), new LocText(LocTextKind.Plain, "x", []));

        Assert.True(LocText.IsValid(a));
        Assert.False(LocText.IsValid(null));
        Assert.False(LocText.IsValid(new LocText((LocTextKind)99, "bad")));
        Assert.False(LocText.IsValid(new LocText(LocTextKind.Plain, new string('x', LocText.MaxKeyLength + 1))));
        Assert.False(LocText.IsValid(new LocText(LocTextKind.Msg, "ok", Context: new string('c', LocText.MaxContextLength + 1))));
        Assert.False(LocText.IsValid(new LocText(LocTextKind.Int, "not-an-int")));
        Assert.False(LocText.IsValid(new LocText(LocTextKind.Float, "NaN")));
        Assert.Throws<ArgumentOutOfRangeException>(() => LocText.Float(double.NaN));

        var deep = LocText.Plain("leaf");
        for (int i = 0; i <= LocText.MaxDepth; i++) deep = LocText.Raw("{1}", deep);
        Assert.False(LocText.IsValid(deep));

        var many = Enumerable.Range(0, LocText.MaxArgs + 1).Select(i => LocText.Int(i)).ToArray();
        Assert.False(LocText.IsValid(new LocText(LocTextKind.Join, ",", many)));
    }

    [Fact]
    public void WorldViewCodecRoundTripsAndValidatesLocalizedPayloads()
    {
        var db = WorldViewCodecTests.Database();
        var codec = new WorldViewCodec(db);
        var view = WorldViewCodecTests.View(db);
        var who = view.Snapshot.Characters[0].Id;

        var noticeLoc = LocText.Tr("Paid c.{1} for bed rental.", LocText.Int(200));
        var barkLoc = LocText.Tr("This isn't mine");
        var floaterLoc = LocText.Tr("*Thunk*");
        var barLoc = LocText.Tr("Lockpicking (Chance {1}%)", LocText.Int(65));
        var ageLoc = LocText.Raw("{1} ({2})", LocText.Tr("Adult"), LocText.Int(100));
        var titleLoc = LocText.Tr("Buying Animals");
        var confirmLoc = LocText.Tr("Buy");
        var convLoc = LocText.Tr("Pay Bounty");
        var tipHeading = LocText.Tr("{1} skill:", LocText.Tr("Strength"));
        var readoutLoc = LocText.Raw("[{1}]", LocText.Tr("Masterwork"));

        var character = view.Snapshot.Characters[0] with
        {
            Bar = new TaskBar(barLoc.Render(), 0.4f, barLoc),
            Hud = new HudView(100, 100, 0, 1,
                [new HudStatLine("Age:", 1, 1) { Text = "Adult", LocalizedText = LocText.Tr("Adult"), Tip = [("Strength skill:", "50")], LocalizedTipKey = tipHeading }])
            {
                StatReadouts = new Dictionary<StatsEnumerated, IReadOnlyList<StatReadout>>
                {
                    [StatsEnumerated.SmithingArmour] = [new("Armour quality:", "[Masterwork]", false, readoutLoc)],
                },
            },
        };
        var populated = view with
        {
            Messages = new(1, [new(1, PlayerMessageKind.Notice, "", noticeLoc.Render()) { Localized = noticeLoc }]),
            Events = new(1, [new(1, Floater.Strike(who, Vector3.Zero, floaterLoc, true))]),
            Snapshot = view.Snapshot with
            {
                Characters = [character],
                Speech = [new SpeechBubble(who, barkLoc.Render(), false) { Localized = barkLoc }],
                CharacterTrade = new CharacterTradeView(1, CharacterTradeKind.AnimalBuying, who, who, titleLoc.Render(), confirmLoc.Render(), 500,
                    [new CharacterTradeRow(who, "Bonedog", 100, [], [("Bonedog", ""), ("Age:", ageLoc.Render())]) { AgeText = ageLoc }])
                { LocalizedTitle = titleLoc, LocalizedConfirm = confirmLoc },
                Conversation = new ConversationView(who, who, who, "Guard", "Beep", convLoc.Render(), [DialogueSystem.LeaveChoice], [], 500)
                { LeaveChoiceIndex = 0, LocalizedText = convLoc },
            },
        };

        var decoded = codec.Decode(codec.Encode(populated));
        Assert.Equal(noticeLoc, Assert.Single(decoded.Messages.Items).Localized);
        Assert.Equal(floaterLoc, Assert.Single(decoded.Events.Floaters).Value.Localized);
        Assert.Equal(barkLoc, Assert.Single(decoded.Snapshot.Speech).Localized);
        Assert.Equal(barLoc, Assert.Single(decoded.Snapshot.Characters).Bar!.Value.Localized);
        Assert.Equal(titleLoc, decoded.Snapshot.CharacterTrade!.LocalizedTitle);
        Assert.Equal(confirmLoc, decoded.Snapshot.CharacterTrade.LocalizedConfirm);
        Assert.Equal(ageLoc, Assert.Single(decoded.Snapshot.CharacterTrade.Rows).AgeText);
        Assert.Equal(convLoc, decoded.Snapshot.Conversation!.LocalizedText);
        Assert.Equal(tipHeading, Assert.Single(decoded.Snapshot.Characters).Hud!.Stats[0].LocalizedTipKey);
        Assert.Equal(readoutLoc, Assert.Single(decoded.Snapshot.Characters).Hud!.StatReadouts![StatsEnumerated.SmithingArmour][0].LocalizedValue);

        var badLoc = new LocText(LocTextKind.Int, "bad");
        Assert.Throws<InvalidDataException>(() => codec.Encode(view with
        {
            Messages = new(1, [new(1, PlayerMessageKind.Notice, "", "x") { Localized = badLoc }]),
        }));
        Assert.Throws<InvalidDataException>(() => codec.Encode(view with
        {
            Events = new(1, [new(1, Floater.Strike(who, Vector3.Zero, "*Thunk*", true) with { Localized = badLoc })]),
        }));
        Assert.Throws<InvalidDataException>(() => codec.Encode(view with
        {
            Snapshot = view.Snapshot with { Speech = [new SpeechBubble(who, "x", false) { Localized = badLoc }] },
        }));
    }

    [Fact]
    public void ServerEnglishPayloadsRenderInClientLocaleAndClientDatabase()
    {
        var previous = Loc.Language;
        var messagesDir = Directory.CreateTempSubdirectory("meitou-remote-loc-").FullName;
        try
        {
            // Server produces all payloads in default English locale with English GameDatabase.
            Loc.Use(GameLanguage.English);
            var serverDb = SyntheticTown.Database(extra:
            [
                SyntheticTown.Rec("wire-race", FcsRecordType.Race, "Race"),
                SyntheticTown.Rec("wire-clothes", FcsRecordType.Armour, "Clothes"),
                SyntheticTown.Rec("food-meat", FcsRecordType.Item, "Dried Meat"),
                SyntheticTown.Rec("part-head", FcsRecordType.LocationalDamage, "Head"),
                SyntheticTown.Rec("model-edge", FcsRecordType.WeaponManufacturer, "Edge Type 1"),
            ]);
            var clientDb = SyntheticTown.Database(extra:
            [
                SyntheticTown.Rec("wire-race", FcsRecordType.Race, "Race"),
                SyntheticTown.Rec("wire-clothes", FcsRecordType.Armour, "Clothes"),
                SyntheticTown.Rec("food-meat", FcsRecordType.Item, "肉干"),
                SyntheticTown.Rec("part-head", FcsRecordType.LocationalDamage, "头部"),
                SyntheticTown.Rec("model-edge", FcsRecordType.WeaponManufacturer, "锋刃1型"),
            ]);

            var baseView = WorldViewCodecTests.View(serverDb);
            var who = baseView.Snapshot.Characters[0].Id;

            var hitLoc = LocText.Tr("*Thunk*");
            var missLoc = LocText.Raw("{1}{2}", LocText.Tr("Failed!"), LocText.Tr(" (No XP)"));
            var koNotice = LocText.Raw("{1}: {2} ({3}%)", LocText.Plain("Beep"), hitLoc, LocText.Int(85));
            var cantAffordBed = LocText.Tr("Can't afford c.{1} for bed rental.", LocText.Int(100));
            var paidBed = LocText.Tr("Paid c.{1} for bed rental.", LocText.Int(100));
            var pickOk = LocText.Tr("Pick success!");
            var pickFail = LocText.Tr("Pick failed");
            var pickNotice = LocText.Tr("{1}: {2}", LocText.Plain("Beep"), pickFail);
            var eatFloater = Floater.Text(who, Vector3.Zero, LocText.Tr("Ate {1}", LocText.Record("food-meat", "Dried Meat")));
            var hitFloater = Floater.Hit(who, Vector3.Zero, false, true, "Head",
                new HitDamage { Cut = 12 }, default, LocText.Record("part-head", "Head"));
            var harvestFail = Floater.HarvestFailed(who, Vector3.Zero, LocText.Tr("Failed"));

            var privateBedBark = LocText.Tr("This isn't mine");
            var pickBar = LocText.Tr("Lockpicking (Chance {1}%)", LocText.Int(75));
            var trainBar = LocText.Tr("Training");
            var tradeTitle = LocText.Tr("Buying Animals");
            var tradeConfirm = LocText.Tr("Buy");
            var ageText = LocText.Raw("{1} ({2})", LocText.Tr("Pup"), LocText.Int(15));
            var payBounty = LocText.Tr("Pay Bounty");
            var strengthHeading = LocText.Tr("{1} skill:", LocText.Tr("Strength"));
            var masterwork = LocText.Raw("[{1}]", LocText.Tr("Masterwork"));
            var weaponModel = LocText.Raw("[{1}]", LocText.Record("model-edge", "Edge Type 1"));

            var serverView = baseView with
            {
                Messages = new(4,
                [
                    new(1, PlayerMessageKind.Notice, "", koNotice.Render()) { Localized = koNotice },
                    new(2, PlayerMessageKind.Notice, "", cantAffordBed.Render()) { Localized = cantAffordBed },
                    new(3, PlayerMessageKind.Notice, "", paidBed.Render()) { Localized = paidBed },
                    new(4, PlayerMessageKind.Notice, "", pickNotice.Render()) { Localized = pickNotice },
                ]),
                Events = new(7,
                [
                    new(1, Floater.Strike(who, Vector3.Zero, hitLoc, true)),
                    new(2, Floater.Strike(who, Vector3.Zero, missLoc, false)),
                    new(3, Floater.Pick(who, Vector3.Zero, pickOk, true)),
                    new(4, Floater.Pick(who, Vector3.Zero, pickFail, false)),
                    new(5, eatFloater),
                    new(6, hitFloater),
                    new(7, harvestFail),
                ]),
                Snapshot = baseView.Snapshot with
                {
                    Characters =
                    [
                        baseView.Snapshot.Characters[0] with
                        {
                            Bar = new TaskBar(pickBar.Render(), 0.5f, pickBar),
                            Hud = new HudView(100, 100, 0, 1,
                                [
                                    new HudStatLine("Age:", 0.15f, 0.15f) { Text = "Pup", LocalizedText = LocText.Tr("Pup") },
                                    new HudStatLine("Strength:", 40, 40) { Tip = [("Strength skill:", "40")], LocalizedTipKey = strengthHeading },
                                ])
                            {
                                StatReadouts = new Dictionary<StatsEnumerated, IReadOnlyList<StatReadout>>
                                {
                                    [StatsEnumerated.SmithingArmour] = [new("Armour quality:", "[Masterwork]", false, masterwork)],
                                    [StatsEnumerated.SmithingWeapon] = [new("Weapon quality:", "[Edge Type 1]", false, weaponModel)],
                                },
                            },
                        },
                    ],
                    Speech = [new SpeechBubble(who, privateBedBark.Render(), false) { Localized = privateBedBark }],
                    CharacterTrade = new CharacterTradeView(1, CharacterTradeKind.AnimalBuying, who, who, tradeTitle.Render(), tradeConfirm.Render(), 1000,
                        [new CharacterTradeRow(who, "Bonedog", 500, [], [("Bonedog", ""), ("Age:", ageText.Render())]) { AgeText = ageText }])
                    { LocalizedTitle = tradeTitle, LocalizedConfirm = tradeConfirm },
                    Conversation = new ConversationView(who, who, who, "Police", "Beep", payBounty.Render(), [DialogueSystem.LeaveChoice], [], 1000)
                    { LeaveChoiceIndex = 0, LocalizedText = payBounty },
                },
            };

            // Verify server text was emitted in English.
            Assert.Equal("*Thunk*", serverView.Events.Floaters[0].Value.Part);
            Assert.Equal("This isn't mine", serverView.Snapshot.Speech[0].Text);

            byte[] wire = new WorldViewCodec(serverDb).Encode(serverView);

            // Client loads synthetic Chinese catalog + clientDb and decodes wire bytes.
            File.WriteAllText(Path.Combine(messagesDir, "main.po"), """
                msgid "*Thunk*"
                msgstr "*咚*"

                msgid "Failed!"
                msgstr "失败！"

                msgid " (No XP)"
                msgstr "（无经验）"

                msgid "This isn't mine"
                msgstr "这不是我的"

                msgid "Can't afford c.{1} for bed rental."
                msgstr "付不起 c.{1} 的租床费。"

                msgid "Paid c.{1} for bed rental."
                msgstr "已支付 c.{1} 租床费。"

                msgid "Pick success!"
                msgstr "撬锁成功！"

                msgid "Pick failed"
                msgstr "撬锁失败"

                msgid "{1}: {2}"
                msgstr "{1}：{2}"

                msgid "Ate {1}"
                msgstr "吃了{1}"

                msgid "Failed"
                msgstr "失败"

                msgid "Lockpicking (Chance {1}%)"
                msgstr "撬锁中（几率 {1}%）"

                msgid "Training"
                msgstr "训练中"

                msgid "Buying Animals"
                msgstr "购买动物"

                msgid "Buy"
                msgstr "购买"

                msgid "Pup"
                msgstr "幼崽"

                msgid "Pay Bounty"
                msgstr "缴纳赏金"

                msgid "[Leave]"
                msgstr "[离开]"

                msgid "Strength"
                msgstr "力量"

                msgid "{1} skill:"
                msgstr "{1}技能："

                msgid "Masterwork"
                msgstr "杰作"
                """);
            Loc.Use(new GameLanguage("zh_CN", false, null, messagesDir, null, null));

            var decoded = new WorldViewCodec(clientDb).Decode(wire);
            using var session = new WorldSession(Vector3.Zero, (-10, -10, 10, 10), (_, _) => 0);
            var ui = new PlayerInterface(session, (_, _) => 0, c => c.Position)
            {
                RecordName = id => clientDb.Find(id)?.ShownName(),
            };

            // 1. Floaters: Stealth KO, Lockpick, Eat (record), Combat damage part (record), HarvestFailed.
            Assert.Equal("*咚*", FloaterText.Format(decoded.Events.Floaters[0].Value, FloaterMode.Simple, ui.RenderLocalized));
            Assert.Equal("失败！（无经验）", FloaterText.Format(decoded.Events.Floaters[1].Value, FloaterMode.Simple, ui.RenderLocalized));
            Assert.Equal("撬锁成功！", FloaterText.Format(decoded.Events.Floaters[2].Value, FloaterMode.Simple, ui.RenderLocalized));
            Assert.Equal("撬锁失败", FloaterText.Format(decoded.Events.Floaters[3].Value, FloaterMode.Simple, ui.RenderLocalized));
            Assert.Equal("吃了肉干", FloaterText.Format(decoded.Events.Floaters[4].Value, FloaterMode.Simple, ui.RenderLocalized));
            Assert.Equal("头部: 12", FloaterText.Format(decoded.Events.Floaters[5].Value, FloaterMode.Full, ui.RenderLocalized));
            Assert.Equal("失败", FloaterText.Format(decoded.Events.Floaters[6].Value, FloaterMode.Simple, ui.RenderLocalized));

            // 2. Notices: Stealth KO, Bed rental, Lockpick.
            Assert.Equal("Beep: *咚* (85%)", ui.RenderLocalized(decoded.Messages.Items[0].Localized!));
            Assert.Equal("付不起 c.100 的租床费。", ui.RenderLocalized(decoded.Messages.Items[1].Localized!));
            Assert.Equal("已支付 c.100 租床费。", ui.RenderLocalized(decoded.Messages.Items[2].Localized!));
            Assert.Equal("Beep：撬锁失败", ui.RenderLocalized(decoded.Messages.Items[3].Localized!));

            // 3. Private bed bark.
            Assert.Equal("这不是我的", ui.RenderLocalized(decoded.Snapshot.Speech[0].Localized!));

            // 4. TaskBar.
            Assert.Equal("撬锁中（几率 75%）", ui.RenderLocalized(decoded.Snapshot.Characters[0].Bar!.Value.Localized!));
            Assert.Equal("训练中", ui.RenderLocalized(trainBar));

            // 5. CharacterTradeView.
            var trade = decoded.Snapshot.CharacterTrade!;
            Assert.Equal("购买动物", ui.RenderLocalized(trade.LocalizedTitle!));
            Assert.Equal("购买", ui.RenderLocalized(trade.LocalizedConfirm!));
            Assert.Equal("幼崽 (15)", ui.RenderLocalized(trade.Rows[0].AgeText!));

            // 6. ConversationView engine texts.
            var conv = decoded.Snapshot.Conversation!;
            Assert.Equal("缴纳赏金", ui.RenderLocalized(conv.LocalizedText!));
            Assert.Equal("[离开]", Loc.Tr(DialogueSystem.LeaveChoice));

            // 7. HudStatLine & StatReadout.
            var hudLines = HudPanels.StatsLines(decoded.Snapshot.Characters[0], "#ffffff", ui.RenderLocalized);
            Assert.Equal("幼崽", hudLines[0].Value);
            Assert.Equal("力量技能：", hudLines[1].TooltipRows![0].Key);
            var readouts = decoded.Snapshot.Characters[0].Hud!.StatReadouts!;
            Assert.Equal("[杰作]", ui.RenderLocalized(readouts[StatsEnumerated.SmithingArmour][0].LocalizedValue!));
            Assert.Equal("[锋刃1型]", ui.RenderLocalized(readouts[StatsEnumerated.SmithingWeapon][0].LocalizedValue!));
        }
        finally
        {
            Loc.Use(previous);
            Directory.Delete(messagesDir, recursive: true);
        }
    }
}

using Meitou.Tests.Combat;

namespace Meitou.Tests.Simulation;

/// <summary>
/// Pins the state hashes of the scripted scenarios the other tests use, so a refactor that is meant to change nothing is checked to change nothing
/// (<see cref="A_scenario_hashes_the_same_at_1_4_and_16_threads"/> only checks that the threads agree with each other). A change of behaviour that is
/// meant must update these numbers in the same commit and say so.
/// </summary>
public class GoldenHashTests(ITestOutputHelper output)
{
    static readonly Dictionary<string, ulong[]> Golden = new()
    {
        ["wander"] = [0x2D136A7E0159B201UL, 0x9BEF3824C974E245UL, 0xAACB1F6EE2F33E58UL, 0x4ED8AFD2FC5433ECUL, 0xD8B3FBFB4038E331UL,
                0xB9DA1F8D0C84AA74UL],
        ["player"] = [0x80DB7E21B5E86A54UL, 0x7D890BBF09AD7AE6UL, 0xC1D1021ABEF50F3DUL, 0x9860FA492E060107UL, 0xF6825400D98A764EUL,
                0xF81CF4D385AFEDE9UL],
        ["roaming"] = [0xCCC474692E377317UL, 0xB40AE6740A1CF78FUL, 0xF4FE490170639303UL, 0xC11D2D9A9B064500UL, 0x65E91B38E8B9DAFDUL,
                0xAEE6B4978F4BB3A8UL],
        ["bodies"] = [0x48357037E6A97F2CUL, 0xFA5489EB805D0EFAUL, 0x36ACB35FB79604D4UL, 0x5AFC53C62E64CF66UL, 0x0CC98FF8C30B8BF0UL,
                0xBF7B663F0AE27069UL, 0x58FEDA14E5B43062UL],
        ["fight"] = [0x039E75BB4FB9066AUL, 0xE1A486F3FBEF2BACUL, 0x71F87582B4AB0EC4UL, 0x64E22DEEDFD63A0BUL, 0xC486CE933756A18EUL],
        ["duels"] = [0xD144FAFED94AF2D5UL, 0x09A29070278E8B48UL, 0xB6459848622669EBUL, 0x3F2122974D6C9814UL, 0x2A4068399851AC95UL,
                0x2F4FCBA40EBCF19CUL],
        ["wander-parts"] = [0x745DB977D7D0AFC1UL, 0x759B69C6C01B252EUL, 0xD2513DAEFBC6FD81UL, 0x36C74DDEBB5F9B6EUL],
        ["town-parts"] = [0x0331BC86861EC29DUL, 0x84A07D4D6D739904UL, 0x56382DCB036F0C2BUL, 0xF4991F21A180F7B4UL],
        ["first-aid"] = [0x43C9E06687038133UL, 0xD38749FA18C96522UL, 0x10DE60365873829BUL, 0xC468DC6CE3F60F6AUL, 0xD8B86FD7ECF464B4UL,
                0xEFB99944402BF09EUL],
        ["aggro"] = [0x487FA499DEB6AD89UL, 0x3AB9E872AEEED0EAUL, 0x9044B0253D351B8AUL, 0xC2C13EF75B068FB3UL, 0x6DD9E6CBD18B2884UL],
        ["goal-fights"] = [0x8B85BCE2573B6723UL, 0xBBC16CF4FA51ED75UL, 0x48D132BC206EAEDCUL, 0xB59E25496F0B44E5UL],
        ["ranged"] = [0x9CBE0814CB648777UL, 0x8F3E4E25C3A30C45UL, 0xDEB0B84DEE48881AUL, 0x0BA354584F67440BUL, 0x2DBF17A94A64C5FEUL],
        ["carry"] = [0x5604F4F9889CBADCUL, 0x983BDA56931A8529UL, 0xEA01499B7E6B6596UL, 0x5C065E7C62C85D38UL, 0x3DDA965483CD1629UL,
                0x6A9493C7800478C8UL, 0xC4A2A287962214E3UL],
        ["crime"] = [0x0060889BB8008495UL, 0x67E7F92065D8E036UL, 0x845C72920DFF3268UL, 0xF2D19974E0AE77F0UL, 0x0CE4FC08E359E377UL,
                0x23DAB7138B72DCC9UL],
        ["build"] = [0x130EFCA1C2E600CAUL, 0x81E922032E34CD58UL, 0x4ED6AC3A772D269DUL, 0xCEDD5BA8A2D06EB0UL, 0x5493182119B88449UL,
                0x7E2734E7401C8F34UL, 0x627231D1F48D9BBCUL, 0x16412D8BD6471430UL],
        ["dialogue"] = [0x620C18F129EDF685UL, 0xD7B799480C48BBD1UL, 0xCD3EED6673E3CBEEUL, 0x310BAC16DABB8052UL, 0x48983414A7F819B2UL,
                0x4309291FD264ECF0UL],
        ["ai"] = [0x2C12FE6099A15EC5UL, 0x145039755F1FE158UL],
        ["arrest"] = [0x38A9C3CE2E43F476UL, 0x8DB905408BE76873UL, 0xE5DA53A2EC14EA4AUL, 0x681A41E1CB53C41DUL, 0x8DC1A8CEDD757C98UL],
        ["kidnap"] = [0x87D677230D0C5ACDUL, 0xE601909FEE4FDB6DUL, 0x87F51647B300EDFCUL, 0x368BBDD1AFA98EA0UL, 0x055B0A084BD14CEAUL],
        ["production"] = [0xE26312C67A19868DUL, 0xD96E447963D3F9C1UL, 0xA503EBF6CA8E68B3UL, 0xE96FD7B64D04597EUL, 0xDEE2699F4A66BCE0UL,
                0xA3437690B4B12A28UL],
        ["wild"] = [0xC52125322C6FF80AUL, 0xB24E22585FD728FBUL, 0xF7455967324D3653UL, 0x56B3E22D0CDDBC82UL],
        ["luckyren"] = [0xDC2BF9BC891C2882UL],
    };

    public static TheoryData<string> ScenarioNames => [.. Scenarios.Select(s => s.Name)];

    static readonly (string Name, Func<int, List<ulong>> Run)[] Scenarios =
    [
        ("wander", t => DeterminismTests.Hashes(7, t)),
        ("player", PlayerTests.Scripted),
        ("roaming", RoamingTests.Scripted),
        ("bodies", t => BodyWiringTests.Hashes(9, t, 2000)),
        ("fight", FightWiringTests.Hashes),
        ("duels", t => DuelTests.Hashes(5, t, out _)),
        ("wander-parts", t => Parts(WanderSystem.Create(11, t, 200, minPartition: 4), 1, 30, 90, 300)),
        ("town-parts", t => Parts(TownParts(t), 1, 40, 200, 700)),
        ("first-aid", FirstAidTests.Scripted),
        ("aggro", t => AggroTests.Hashes(t)),
        ("goal-fights", AggroTests.GoalFightHashes),
        ("ranged", t => RangedTests.Hashes(t)),
        ("carry", CarryTests.Scripted),
        ("crime", CrimeTests.Scripted),
        ("build", ConstructionTests.Scripted),
        ("dialogue", DialogueTests.Scripted),
        ("ai", AiTests.Scripted),
        ("arrest", ArrestTests.Scripted),
        ("kidnap", KidnapTests.Scripted),
        ("production", ProductionTests.Scripted),
        ("wild", WildTests.Scripted),
        ("luckyren", LuckyrenTests.Scripted),
    ];

    /// <summary>
    /// A roaming town with bodies and feeding, cut into many partitions (the other worlds here are mostly one partition at the default size).
    /// </summary>
    static Meitou.Simulation.World TownParts(int threads)
    {
        var db = SyntheticTown.Database(roaming: true, anatomy: true, items: true);
        return SyntheticTown.World(21, threads, db: db, bodies: true, bodyTimeScale: 2000, feed: new Meitou.Simulation.Items.FeedSettings(),
                minPartition: 4);
    }

    static List<ulong> Parts(Meitou.Simulation.World w, params int[] checkpoints)
    {
        using var world = w;
        var hashes = new List<ulong>();
        int ran = 0;
        foreach (int target in checkpoints)
        {
            world.RunTicks(target - ran);
            ran = target;
            hashes.Add(world.StateHash());
        }
        return hashes;
    }

    [Fact]
    public void Scripted_scenarios_hash_as_pinned()
    {
        var failures = new List<string>();
        foreach (var (name, run) in Scenarios)
        {
            var got = run(4);
            output.WriteLine($"[\"{name}\"] = [{string.Join(", ", got.Select(h => $"0x{h:X16}UL"))}],");
            if (!Golden.TryGetValue(name, out var want)) failures.Add($"{name}: not pinned");
            else if (!want.SequenceEqual(got)) failures.Add($"{name}: hashes changed");
        }

        Assert.True(failures.Count == 0, string.Join("; ", failures));
    }

    [Theory, MemberData(nameof(ScenarioNames))]
    public void A_scenario_hashes_the_same_at_1_4_and_16_threads(string name)
    {
        var run = Scenarios.Single(s => s.Name == name).Run;
        var one = run(1);
        output.WriteLine($"[\"{name}\"] = [{string.Join(", ", one.Select(h => $"0x{h:X16}UL"))}],");

        Assert.Equal(one, run(4));
        Assert.Equal(one, run(16));
    }
}

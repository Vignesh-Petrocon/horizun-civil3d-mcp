using System.Text.Json.Nodes;
using Horizun.Civil3D.Core;
using Microsoft.Win32;

namespace Horizun.Civil3D.Core.Tests;

/// <summary>
/// EIP fork (DEC-0135): the plug-in asks the person, through the EIP Tools Store, before every applied drawing edit,
/// whichever client sends it. Saving, exporting, erasing, purging, data shortcuts and C# are refused; dry runs and reads
/// pass; without a Tools Store that checks the licence first, nothing is written.
/// </summary>
public class EipChangeGateTests
{
#pragma warning disable CA1416
    private static readonly MachinePolicy Writable = MachinePolicy.FromValue(0, RegistryValueKind.DWord);
    private static readonly MachinePolicy ReadOnly = MachinePolicy.FromValue(1, RegistryValueKind.DWord);
#pragma warning restore CA1416

    private sealed class FakeBroker : IEipBroker
    {
        public string? Answer = """{"ok":true,"approval":"pending","checked":true}""";
        public readonly List<JsonObject> Requests = new();
        public string? Request(string json)
        {
            var r = (JsonObject)JsonNode.Parse(json)!;
            Requests.Add(r);
            return Hz.Str(r, "op") == "ai-event" ? """{"ok":true}""" : Answer;
        }
        public IEnumerable<JsonObject> Asked => Requests.Where(r => Hz.Str(r, "op") == "approval");
        public IEnumerable<string?> Events => Requests.Where(r => Hz.Str(r, "op") == "ai-event").Select(r => Hz.Str(r, "outcome"));
    }

    private static EipChangeGate Gate(FakeBroker broker, MachinePolicy? policy = null) =>
        new(broker, () => policy ?? Writable, "DOMAIN\\alice", "DESKTOP-TEST");

    /// <summary>A tool with an action of each class, from the real contract.</summary>
    private static (ToolContract Tool, string Act, string? Never) WithActions()
    {
        foreach (var c in Contract.All.Where(c => c.Command != null))
        {
            var actions = EipActSection.Actions(c);
            var act = actions.FirstOrDefault(a => c.EffectFor(new JsonObject { ["action"] = a }) == ToolEffect.SafeWrite);
            var never = actions.FirstOrDefault(a => c.EffectFor(new JsonObject { ["action"] = a }) >= ToolEffect.FullWrite);
            if (act != null && never != null) return (c, act, never);
        }
        throw new InvalidOperationException("no tool with both a SafeWrite and a FullWrite action");
    }

    private static JsonObject Args(string action, bool? dryRun, string token = "tok-1") => new()
    {
        ["action"] = action,
        ["dry_run"] = dryRun,
        ["confirmation_token"] = token,
        ["target_document"] = "Site.dwg",
        ["name"] = "C-ROAD",
    };

    [Fact]
    public void DryRuns_Reads_AndAReadOnlyPolicy_PassWithoutAsking()
    {
        var (tool, act, _) = WithActions();
        var broker = new FakeBroker();
        Assert.False(Gate(broker).Check(tool, Args(act, dryRun: true)).Refused);
        Assert.False(Gate(broker).Check(tool, Args(act, dryRun: null)).Refused); // the bridge's default is a dry run
        var read = Contract.All.First(c => c.Command != null && c.MaxEffect == ToolEffect.Read);
        Assert.False(Gate(broker).Check(read, new JsonObject()).Refused);
        Assert.False(Gate(broker, ReadOnly).Check(tool, Args(act, dryRun: false)).Refused); // Settings refuses it
        Assert.Empty(broker.Requests);
    }

    [Fact]
    public void FullWrites_AndCSharp_AreRefused_WithoutAsking()
    {
        var (tool, _, never) = WithActions();
        var broker = new FakeBroker();
        var outcome = Gate(broker).Check(tool, Args(never!, dryRun: false));
        Assert.Equal(EipCodes.Never, outcome.Code);
        Assert.Contains("no setting allows it", outcome.Message); // DEC-0138: not a switch anyone can turn on
        // Whatever dry_run says: a never call doesn't depend on the command treating it as a preview.
        Assert.Equal(EipCodes.Never, Gate(broker).Check(tool, Args(never!, dryRun: null)).Code);
        Assert.Equal(EipCodes.Never, Gate(broker).Check(tool, Args(never!, dryRun: true)).Code);
        var csharp = Contract.All.First(c => c.Effect == ToolEffect.UnsafeCode);
        Assert.Equal(EipCodes.Never, Gate(broker).Check(csharp, new JsonObject { ["code"] = "1" }).Code); // C# has no dry run
        Assert.Empty(broker.Asked);
        Assert.Equal(Enumerable.Repeat("refused-never", 4), broker.Events);
        // Under a read-only policy Settings refuses them, as before.
        Assert.False(Gate(new FakeBroker(), ReadOnly).Check(tool, Args(never!, dryRun: null)).Refused);
    }

    [Fact]
    public void AnEdit_IsAsked_ThenRuns_OnceApproved_AndIsAudited()
    {
        var (tool, act, _) = WithActions();
        var broker = new FakeBroker();
        var gate = Gate(broker);
        var first = gate.Check(tool, Args(act, dryRun: false));
        Assert.Equal(EipCodes.ApprovalPending, first.Code);
        Assert.Contains("EIP Tools Store on DESKTOP-TEST", first.Message);
        Assert.Contains("confirmation token wasn't used", first.Message);
        Assert.Contains("the approval still counts for it", first.Message); // DEC-0143: a new dry run keeps the approval
        var asked = Assert.Single(broker.Asked);
        Assert.Equal("horizun-civil3d-mcp", Hz.Str(asked, "toolId"));
        Assert.Equal(tool.Name, Hz.Str(asked, "tool"));
        Assert.Equal(act, Hz.Str(asked, "action"));
        Assert.Equal("Site.dwg", Hz.Str(asked, "document"));
        Assert.DoesNotContain("tok-1", Hz.Str(asked, "summary")); // the token isn't shown
        Assert.Contains("name: \"C-ROAD\"", Hz.Str(asked, "summary"));

        broker.Answer = """{"ok":true,"approval":"approved","checked":true}""";
        var retry = gate.Check(tool, Args(act, dryRun: false));
        Assert.False(retry.Refused);
        Assert.True(retry.Approved);
        gate.Ran(retry);
        Assert.Equal(new[] { "sent" }, broker.Events);
    }

    [Theory]
    [InlineData("""{"ok":true,"approval":"denied","checked":true}""", EipCodes.ApprovalDenied)]
    [InlineData("""{"ok":true,"approval":"refused","reason":"Your organisation lets AI apps only read through this tool.","checked":true}""", EipCodes.NotAllowed)]
    [InlineData("""{"ok":true,"approval":"approved"}""", EipCodes.Unavailable)] // an older Tools Store, which didn't check the licence
    [InlineData(null, EipCodes.Unavailable)] // no Tools Store, or not EIP's
    [InlineData("not json", EipCodes.Unavailable)]
    public void AnythingButAnApprovalFromAToolsStoreThatChecked_RefusesTheEdit(string? answer, string code)
    {
        var (tool, act, _) = WithActions();
        var outcome = Gate(new FakeBroker { Answer = answer }).Check(tool, Args(act, dryRun: false));
        Assert.Equal(code, outcome.Code);
        Assert.False(outcome.Approved);
        // DEC-0139: a denial sends the AI app to a new dry run, not to the same request once 10 minutes have passed (its
        // token would have expired by then); a missing Tools Store names the installed one.
        if (code == EipCodes.ApprovalDenied) Assert.Contains("even after a new dry run", outcome.Message); // DEC-0143
        if (code == EipCodes.Unavailable) Assert.Contains("A portable copy can't approve changes", outcome.Message);
    }

    [Fact]
    public void TheKey_CoversTheDrawingAndTheChange_NotTheTokenNorTheKeyOrder()
    {
        var gate = Gate(new FakeBroker());
        var a = (JsonObject)JsonNode.Parse("""{"action":"create","dry_run":false,"confirmation_token":"t1","target_document":"Site.dwg"}""")!;
        var b = (JsonObject)JsonNode.Parse("""{"target_document":"Site.dwg","confirmation_token":"t1","dry_run":false,"action":"create"}""")!;
        Assert.Equal(gate.KeyOf("horizun_c3d_layers", a), gate.KeyOf("horizun_c3d_layers", b));
        var otherToken = (JsonObject)JsonNode.Parse("""{"action":"create","dry_run":false,"confirmation_token":"t2","target_document":"Site.dwg"}""")!;
        var otherDrawing = (JsonObject)JsonNode.Parse("""{"action":"create","dry_run":false,"confirmation_token":"t1","target_document":"Other.dwg"}""")!;
        // DEC-0143: the person approves the change they read, not one dry run's token, which they never see. After the
        // drawing moves and the dry run is run again, the new token's request finds the same approval.
        Assert.Equal(gate.KeyOf("horizun_c3d_layers", a), gate.KeyOf("horizun_c3d_layers", otherToken));
        Assert.Equal(EipChangeGate.Summary(Contract.Find("horizun_c3d_layers")!, a), EipChangeGate.Summary(Contract.Find("horizun_c3d_layers")!, otherToken));
        Assert.NotEqual(gate.KeyOf("horizun_c3d_layers", a), gate.KeyOf("horizun_c3d_layers", otherDrawing));
        var otherChange = (JsonObject)JsonNode.Parse("""{"action":"create","dry_run":false,"confirmation_token":"t1","target_document":"Site.dwg","new_name":"X"}""")!;
        Assert.NotEqual(gate.KeyOf("horizun_c3d_layers", a), gate.KeyOf("horizun_c3d_layers", otherChange));
    }

    [Fact]
    public void WouldAsk_ExactlyForTheCallsTheGateAsksAbout()
    {
        // DEC-0143: the dispatcher checks the confirmation against the drawing first for these, and only these.
        var (tool, act, never) = WithActions();
        Assert.True(Gate(new FakeBroker()).WouldAsk(tool, Args(act, dryRun: false)));
        Assert.False(Gate(new FakeBroker()).WouldAsk(tool, Args(act, dryRun: true)));   // a dry run
        Assert.False(Gate(new FakeBroker()).WouldAsk(tool, Args(act, dryRun: null)));   // Horizun's default: a dry run
        Assert.False(Gate(new FakeBroker(), ReadOnly).WouldAsk(tool, Args(act, dryRun: false))); // Settings refuses it
        Assert.False(Gate(new FakeBroker()).WouldAsk(tool, Args(never!, dryRun: false))); // never: refused without asking
    }

    // ---------------- EIP's act section, from the contract ----------------

    private static string ActFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "eip"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("repository root not found"), "eip", "eip-act.json");
    }

    [Fact]
    public void EipActJson_IsTheContractsActSection()
    {
        // eip/make_eip_package.py puts eip/eip-act.json in the package. Rebuild it after a contract change with
        // HZ_WRITE_EIP_ACT=1 dotnet test --filter EipActJson_IsTheContractsActSection, and review the diff.
        var expected = EipActSection.Tools().ToJsonString(Hz.Indented).Replace("\r\n", "\n") + "\n";
        if (Environment.GetEnvironmentVariable("HZ_WRITE_EIP_ACT") == "1") File.WriteAllText(ActFile(), expected);
        Assert.Equal(expected, File.ReadAllText(ActFile()).Replace("\r\n", "\n"));
    }

    [Fact]
    public void EveryToolAndAction_IsClassed_AndNoWriteBeyondEditsCanBeApproved()
    {
        var tools = EipActSection.Tools();
        Assert.Equal(Contract.All.Count, tools.Count);
        Assert.True(tools.Count <= 512); // EIP's upload limits (McpActRules.MaxTools, MaxValues)
        foreach (var c in Contract.All)
        {
            var actions = EipActSection.Actions(c);
            Assert.True(actions.Count <= 64, c.Name + " has more than 64 actions");
            // EIP's launcher classes a call by its action, and a call without one as never: every tool classed per
            // action must require it, or a read that leaves it out would be refused through EIP.
            if (actions.Count > 0)
                Assert.True(c.InputSchema["required"] is JsonArray req && req.Any(r => r?.GetValue<string>() == "action"),
                    c.Name + " is classed per action but doesn't require \"action\"");
            foreach (var a in actions.DefaultIfEmpty())
            {
                var effect = a == null ? c.Effect : c.EffectFor(new JsonObject { ["action"] = a });
                var cls = a == null ? Hz.Str(tools, c.Name) : Hz.Str(tools[c.Name]!["values"] as JsonObject, a);
                Assert.Equal(EipActSection.ClassOf(effect), cls);
                if (effect >= ToolEffect.FullWrite) Assert.Equal("never", cls);
            }
        }
        Assert.Equal("never", Hz.Str(tools, Contract.All.First(c => c.Effect == ToolEffect.UnsafeCode).Name));
    }
}

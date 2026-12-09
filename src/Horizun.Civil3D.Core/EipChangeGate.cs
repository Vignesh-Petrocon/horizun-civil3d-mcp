// -----------------------------------------------------------------------------
// Horizun Civil 3D MCP - the person approves every change (EIP fork, EIP decision DEC-0135).
//
// Any program running as the person can read the discovery file and drive the plug-in over its pipe, so the
// approval can't live in EIP's launcher alone. Unless IT's machine policy makes Civil 3D read-only (Settings then
// refuses every write), every applied write is checked here, on the pipe thread, before it is queued for Civil 3D:
//   * a typed drawing edit (SafeWrite) with dry_run false is asked of the person through the EIP Tools Store: the
//     first call is refused with "waiting for approval" (the confirmation token is NOT used up), and once the person
//     allows it there, the same call again runs, once;
//   * saving, exporting, erasing, purging, publishing or changing data-shortcut projects (FullWrite) and C# (UnsafeCode)
//     are refused, dry run or not; referencing a data shortcut is an edit the person is asked about
//     (EIP's never list, built from this contract: EipActSection);
//   * dry runs, reads and target changes pass as before: they change no drawing;
//   * without an EIP Tools Store that checks the licence first (1.11.0 or later, running as this person), nothing
//     is written.
// settings.json still narrows what runs (pause, tool lists, profile): this gate only ever adds a question.
// -----------------------------------------------------------------------------
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Horizun.Civil3D.Core;

/// <summary>The EIP Tools Store's licence pipe: one JSON line out, one back; null when it can't be reached or isn't EIP's.</summary>
public interface IEipBroker
{
    string? Request(string json);
}

public static class EipCodes
{
    public const string ApprovalPending = "approval_pending";
    public const string ApprovalDenied = "approval_denied";
    public const string Never = "eip_never";
    public const string NotAllowed = "eip_not_allowed";
    public const string Unavailable = "eip_unavailable";
}

public sealed class EipChangeGate
{
    /// <summary>This server's tool id on EIP: its licence, and its approvals in the Tools Store.</summary>
    public const string ToolId = "horizun-civil3d-mcp";

    private readonly IEipBroker _broker;
    private readonly Func<MachinePolicy> _policy;
    private readonly string _user;
    private readonly string _computer;

    public EipChangeGate(IEipBroker broker, Func<MachinePolicy> policy, string user, string computer)
    {
        _broker = broker;
        _policy = policy;
        _user = user;
        _computer = computer;
    }

    public static EipChangeGate ForThisComputer() =>
        new(new EipBrokerPipe(), MachinePolicy.Read, Environment.UserDomainName + "\\" + Environment.UserName, Environment.MachineName);

    public sealed class Outcome
    {
        public string? Code { get; set; }
        public string? Message { get; set; }
        public bool Refused => Code != null;
        /// <summary>The person approved this call: once it has run, EIP's audit hears it was sent.</summary>
        public bool Approved { get; set; }
        public string? Tool { get; set; }
        public string? Action { get; set; }
        public string? Document { get; set; }
    }

    /// <summary>A call that would change the drawing now: C#, or a write whose dry_run is explicitly false.</summary>
    public static bool IsAppliedWrite(ToolEffect effect, JsonObject? args) =>
        effect == ToolEffect.UnsafeCode || (effect >= ToolEffect.SafeWrite && Hz.Bool(args, "dry_run") == false);

    /// <summary>Checks one call on the pipe thread, before it is queued. Never touches Civil 3D.</summary>
    public Outcome Check(ToolContract contract, JsonObject? args)
    {
        var go = new Outcome();
        if (_policy().ForcesReadOnly) return go; // Settings refuses every write, as before
        var effect = contract.EffectFor(args);
        // Never calls are refused whatever dry_run says, as EIP's launcher does: a save, export or C# call must not
        // depend on each command treating a missing dry_run as a preview.
        if (effect < ToolEffect.FullWrite && !IsAppliedWrite(effect, args)) return go;

        go.Tool = contract.Name;
        go.Action = Clip(Hz.Str(args, "action"), 128);
        go.Document = Clip(Hz.Str(args, "target_document"), 260);
        var what = go.Action == null ? contract.Name : contract.Name + " (" + go.Action + ")";

        if (effect >= ToolEffect.FullWrite)
        {
            Event(go, "refused-never");
            go.Code = EipCodes.Never;
            go.Message = what + " is never available to AI apps through EIP: no setting allows it (saving, exporting, erasing, purging, publishing data shortcuts and " +
                         "C# stay with the person). Nothing ran. Ask the person to do it themselves in Civil 3D. You can still read the drawing.";
            return go;
        }

        var request = new JsonObject
        {
            ["op"] = "approval",
            ["key"] = KeyOf(contract.Name, args),
            ["toolId"] = ToolId,
            ["tool"] = contract.Name,
            ["action"] = go.Action,
            ["document"] = go.Document,
            ["client"] = "an AI app",
            ["summary"] = Summary(contract, args),
        };
        JsonObject? reply = null;
        try { reply = _broker.Request(request.ToJsonString(Hz.Compact)) is { } line ? JsonNode.Parse(line) as JsonObject : null; }
        catch (Exception) { }
        if (reply == null || Hz.Bool(reply, "checked") != true)
        {
            go.Code = EipCodes.Unavailable;
            // DEC-0139: only the installed Tools Store can approve, so a portable copy, or the console agent, isn't enough.
            go.Message = what + " didn't run: a change needs the EIP Tools Store (1.11.0 or later), installed with its Setup, running and signed in on " +
                         _computer + ", to check the licence and ask the person. A portable copy can't approve changes. Nothing ran. You can still read the drawing.";
            return go;
        }
        switch (Hz.Str(reply, "approval"))
        {
            case "approved":
                go.Approved = true;
                return go;
            case "denied":
                go.Code = EipCodes.ApprovalDenied;
                // DEC-0139: the token from the dry run lasts 10 minutes too, so a retry needs a new dry run and its new token,
                // which is a new request: the person is asked again.
                // DEC-0143: the token isn't part of the request, so a new dry run doesn't make it a new one.
                go.Message = "The person denied " + what + " in the EIP Tools Store, so it didn't run. Don't send it again, even after a new dry run: " +
                             "the same change stays denied for up to 10 minutes; after that, sending it asks the person again.";
                return go;
            case "refused":
                go.Code = EipCodes.NotAllowed;
                go.Message = "EIP didn't run " + what + ": " + Hz.Str(reply, "reason") + " You can still read the drawing.";
                return go;
            default:
                go.Code = EipCodes.ApprovalPending;
                go.Message = "Waiting for the person's approval of " + what + " in the EIP Tools Store on " + _computer + ". Nothing ran yet, " +
                             "and the confirmation token wasn't used. Ask them to approve it there, then send the same request again. If its token has " +
                             "expired by then (10 minutes after the dry run), run the dry run again and send the change with the new token: the approval still counts for it.";
                return go;
        }
    }

    /// <summary>After an approved call ran: EIP's audit log hears it was sent to Civil 3D.</summary>
    public void Ran(Outcome outcome)
    {
        if (outcome.Approved && outcome.Tool != null) Event(outcome, "sent");
    }

    private void Event(Outcome o, string outcome)
    {
        try
        {
            _broker.Request(new JsonObject
            {
                ["op"] = "ai-event", ["toolId"] = ToolId, ["tool"] = o.Tool, ["action"] = o.Action, ["document"] = o.Document,
                ["client"] = "an AI app", ["outcome"] = outcome,
            }.ToJsonString(Hz.Compact));
        }
        catch (Exception) { /* the audit never stops the answer */ }
    }

    /// <summary>
    /// This exact request: tool id, Windows user, tool and its arguments as canonical JSON, without the dry run's
    /// confirmation token. The person approves the change they read on that drawing (target_document is an argument), not
    /// one dry run's token, which they never see (eip-platform DEC-0143): when the drawing moves and the AI app runs the dry
    /// run again, the new token's request is the same request, so the approval isn't lost. Horizun's own confirmation check
    /// still guards the run, and one approval still allows one run.
    /// </summary>
    public string KeyOf(string tool, JsonObject? args)
    {
        var request = new JsonObject();
        if (args != null)
            foreach (var kv in args)
                if (kv.Key != "confirmation_token") request[kv.Key] = kv.Value?.DeepClone();
        return Hz.Sha256Hex(ToolId + "\n" + _user + "\n" + tool + "\n" + Hz.Canonical(request));
    }

    /// <summary>
    /// Whether <see cref="Check"/> would ask the person about this call (an applied typed edit, with the machine policy not
    /// read-only): the dispatcher then checks the confirmation against the drawing first (DEC-0143).
    /// </summary>
    public bool WouldAsk(ToolContract contract, JsonObject? args)
    {
        if (_policy().ForcesReadOnly) return false;
        var effect = contract.EffectFor(args);
        return effect < ToolEffect.FullWrite && IsAppliedWrite(effect, args);
    }

    /// <summary>What the person reads: the tool, its action, and the arguments in short (no token, no long values).</summary>
    public static string Summary(ToolContract contract, JsonObject? args)
    {
        var sb = new StringBuilder(contract.Title);
        if (Hz.Str(args, "action") is { } action) sb.Append(": ").Append(action);
        if (args != null)
        {
            var parts = new List<string>();
            foreach (var kv in args.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (kv.Key is "action" or "dry_run" or "confirmation_token" or "target_document") continue;
                var value = kv.Value switch
                {
                    JsonArray a => a.Count + " item" + (a.Count == 1 ? "" : "s"),
                    JsonObject => "{…}",
                    null => "null",
                    _ => kv.Value.ToJsonString(Hz.Compact),
                };
                parts.Add(kv.Key + ": " + (value.Length > 60 ? value.Substring(0, 60) + "…" : value));
                if (parts.Count == 6) break;
            }
            if (parts.Count > 0) sb.Append(" (").Append(string.Join(", ", parts)).Append(')');
        }
        return Clip(sb.ToString(), 480)!;
    }

    private static string? Clip(string? s, int max) => s == null || s.Length <= max ? s : s.Substring(0, max - 1) + "…";
}

/// <summary>
/// The EIP Tools Store's pipe, <c>EIP.Licensing.&lt;user&gt;</c>. Only the installed Tools Store's own process counts: any
/// program running as the person could open a pipe of that name and answer "approved", so the server's process is
/// checked against the Tools Store's install path. A program that replaces EIP's installed files is beyond any check made
/// as the same person.
/// </summary>
public sealed class EipBrokerPipe : IEipBroker
{
    private static readonly TimeSpan ConnectWithin = TimeSpan.FromSeconds(2), AnswerWithin = TimeSpan.FromSeconds(10);

    public static string PipeName => "EIP.Licensing." + Environment.UserName;

    public static string ToolsStoreExe => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EIP.ToolsStore", "current", "EIP.ToolsStore.exe");

    public string? Request(string json)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return null;
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
            pipe.Connect((int)ConnectWithin.TotalMilliseconds);
            if (!IsToolsStore(pipe)) return null;
            var bytes = new UTF8Encoding(false).GetBytes(json + "\n");
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
            var read = Task.Run(() => reader.ReadLine());
            return read.Wait(AnswerWithin) ? read.Result : null; // the pipe is closed on the way out, which ends the read
        }
        catch (Exception) { return null; }
    }

    private static bool IsToolsStore(NamedPipeClientStream pipe)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid)) return false;
        using var server = Process.GetProcessById((int)pid);
        var path = server.MainModule?.FileName;
        return path != null && string.Equals(Path.GetFullPath(path), Path.GetFullPath(ToolsStoreExe), StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint serverProcessId);
}

/// <summary>
/// EIP's act section for this server (eip-mcp.json schema 2), from the contract itself, so a new tool or action can't be
/// missed: reads and target changes are "read", typed drawing edits "act", everything else "never". A tool with actions
/// is classed per action, from its input schema's action list. eip/eip-act.json holds the result, and a test keeps the
/// two equal.
/// </summary>
public static class EipActSection
{
    public static string ClassOf(ToolEffect e) => e switch
    {
        ToolEffect.Read or ToolEffect.HostState => "read",
        ToolEffect.SafeWrite => "act",
        _ => "never",
    };

    public static JsonObject Tools()
    {
        var tools = new JsonObject();
        foreach (var c in Contract.All.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            var actions = Actions(c);
            if (actions.Count == 0)
            {
                tools[c.Name] = ClassOf(c.Effect);
                continue;
            }
            var values = new JsonObject();
            foreach (var a in actions)
            {
                var args = new JsonObject { ["action"] = a };
                values[a] = ClassOf(c.EffectFor(args));
            }
            tools[c.Name] = new JsonObject { ["argument"] = "action", ["values"] = values };
        }
        return tools;
    }

    /// <summary>The tool's actions: its schema's action enum, plus any action with its own effect.</summary>
    public static List<string> Actions(ToolContract c)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        if (c.InputSchema["properties"] is JsonObject props && props["action"] is JsonObject action && action["enum"] is JsonArray values)
            foreach (var v in values)
                if (v is JsonValue jv && jv.TryGetValue<string>(out var s)) set.Add(s);
        if (c.ActionEffects != null) foreach (var a in c.ActionEffects.Keys) set.Add(a);
        return set.ToList();
    }
}

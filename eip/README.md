# EIP fork of Horizun Civil 3D MCP

This fork of [HorizunGroup/horizun-civil3d-mcp](https://github.com/HorizunGroup/horizun-civil3d-mcp) (Apache-2.0,
community edition 0.9.7) is published through EIP's Tools Store as an "MCP server" tool, `horizun-civil3d-mcp`
(EIP decision DEC-0126, desktop MCP plan decision 8).

## What the fork changes

One thing, on branch `eip/machine-policy` from tag `v0.9.7`:

- `HKLM\SOFTWARE\Policies\HorizunCivil3DMcp`, value `ReadOnly` (DWORD) = 1, forces the `read_only` permission profile
  and keeps the C# tool off, whatever `settings.json`, the "Canal C#" button or the "Escritura completa" button say.
  The buttons write nothing while it is set.
- A key that exists but can't be read, or a `ReadOnly` value of the wrong type, fails closed to read-only.
- The server and the plug-in both apply it (`Settings.Load`, `src/Horizun.Civil3D.Core/MachinePolicy.cs`).
  Refusals say "ask your IT administrator".
- Tests: `tests/Horizun.Civil3D.Core.Tests/MachinePolicyTests.cs`.

Only administrators can write under `HKLM\SOFTWARE\Policies` (Group Policy, Intune), so neither the person nor an AI
app can lift it. The policy is optional: where it isn't set, EIP's launcher still starts the server, and every change
needs the person's approval as below (EIP decision DEC-0137). `ReadOnly=1` locks the computer read-only; a value EIP
doesn't know, or can't read, refuses to start.

And (EIP decision DEC-0135, on branch `eip/machine-policy`), **the person approves each change, from any client**.
Unless the policy makes Civil 3D read-only, the plug-in checks every applied write on the pipe thread, before it is
queued (`src/Horizun.Civil3D.Core/EipChangeGate.cs`, called from `Dispatcher.Invoke`):
- a typed drawing edit (SafeWrite) with `dry_run: false` is asked of the person through the EIP Tools Store. The first
  call is refused with `approval_pending`, and the dry run's confirmation token stays valid; once the person allows it
  there, the same call runs, once. Before the person is asked, and before an approval is used, the confirmation is
  checked against the drawing without spending it, so a drawing that moved is refused first; the approval doesn't
  depend on the token, so after a new dry run the same change keeps it (EIP decisions DEC-0139, DEC-0143). `approval_denied` and `eip_not_allowed` (the organisation, the licence or the
  computer doesn't allow changes) don't run;
- saving, exports, plotting, erasing entities or points, purge, publishing or changing data-shortcut projects
  (FullWrite) and C# (UnsafeCode) are refused with `eip_never`; referencing a data shortcut is asked like any edit;
- dry runs and reads pass as before;
- without the EIP Tools Store 1.11.0 or later running as the person, which checks the licence before asking, every
  applied write is refused with `eip_unavailable`. Only the installed Tools Store's own process is trusted on its pipe.

`settings.json` still narrows what runs (pause, tool lists, permission profile): the gate only adds a question. With no
policy key at all, writes need the same approval. EIP's act section, `eip/eip-act.json`, is built from the contract
(`EipActSection`) and a test keeps the two equal: rebuild it with `HZ_WRITE_EIP_ACT=1` after a contract change.

## Building the EIP package (Civil 3D 2026)

Civil 3D 2026 from update 2026.2.2 runs .NET 10, so the plug-in is built for net10. Autodesk's reference DLLs come from
their NuGet packages; no Civil 3D install is needed:

| File in the reference folder | NuGet package |
|---|---|
| `accoremgd.dll` | AutoCAD.NET.Core 25.1.1 (`AcCoreMgd.dll`) |
| `acdbmgd.dll` | AutoCAD.NET.Model 25.1.1 (`AcDbMgd.dll`) |
| `acmgd.dll`, `AdWindows.dll` | AutoCAD.NET 25.1.1 |
| `ACA\AecBaseMgd.dll` | Civil3D.NET 13.8.1516 |
| `C3D\AeccDbMgd.dll`, `C3D\AeccPressurePipesMgd.dll`, `C3D\AeccDataShortcutMgd.dll` | Civil3D.NET 13.8.1516 |

```powershell
dotnet publish src/Horizun.Civil3D.Server/Horizun.Civil3D.Server.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o out/server
dotnet build src/Horizun.Civil3D.Plugin/Horizun.Civil3D.Plugin.csproj -c Release -p:Civil3DYear=2026 -p:Civil3DRuntime=net10 -p:HorizunEdition=release -p:AcadDir=<reference folder> -o out/plugin2026
python -I eip/make_eip_package.py out/server out/plugin2026 out/horizun-civil3d-mcp-0.9.11-eip.zip
```

The package:
- `eip-mcp.json` starts `server/horizun-civil3d-mcp.exe` over stdio, with `readOnly.machinePolicy` on the key above;
- `addin/Horizun.Civil3D.bundle` carries `eip-plugin.json` (`"loader": "autodesk"`, `"enforcement": "none"`), so
  EIP's loader loads it only while the licence is valid;
- LICENSE and NOTICE travel with both halves.

## Licence and name

The code is Apache-2.0: see `LICENSE` and `NOTICE`, which records this fork's change. The licence gives no rights to the
"Horizun" name or marks. That's fine for internal testing; decide before publishing outside the organisation.

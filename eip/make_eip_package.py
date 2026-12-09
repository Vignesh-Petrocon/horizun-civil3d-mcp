"""Builds the EIP "MCP server" package of this fork (see eip/README.md).

Usage: python -I eip/make_eip_package.py <server-publish-dir> <plugin-2026-dir> <out.zip>
"""
import hashlib, json, os, sys, zipfile

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TOOL = "horizun-civil3d-mcp"
VERSION = "0.9.12"

server_dir, plugin_dir, out = sys.argv[1:4]

# EIP's "Read and act" (eip-platform DEC-0135): with IT's HorizunCivil3DMcp policy at ReadOnly=1 nothing changes, as
# before. Otherwise the plug-in asks the person, through the EIP Tools Store, before each applied drawing edit, from any
# client ("approval": "addin", src/Horizun.Civil3D.Core/EipChangeGate.cs). eip/eip-act.json classes every tool and action
# from the contract (EipActSection; a test keeps it equal): reads "read", typed edits "act", saving, exports, erasing
# entities or points, purge, publishing or changing data-shortcut projects and C# "never" (referencing a data shortcut is
# "act"). settings.json still narrows what runs.
with open(os.path.join(REPO, "eip", "eip-act.json"), encoding="utf-8") as f:
    act_tools = json.load(f)

manifest = {
    "schemaVersion": 2,
    "start": "server/horizun-civil3d-mcp.exe",
    "args": [],
    "transport": "stdio",
    "env": {},
    "readOnly": {"machinePolicy": {"key": "HKLM\\Software\\Policies\\HorizunCivil3DMcp", "value": "ReadOnly", "equals": 1}},
    "act": {"policyAllows": 0, "approval": "addin", "dryRunArgument": "dry_run", "tools": act_tools},
    "clients": ["claude-desktop", "claude-code", "vscode"],
}
plugin = {"schema": 1, "product": TOOL, "loader": "autodesk", "enforcement": "none"}
contents = f"""<?xml version="1.0" encoding="utf-8"?>
<ApplicationPackage SchemaVersion="1.0" AppVersion="{VERSION}"
    ProductCode="{{6B1C2E4A-7D3F-4A8B-9E21-C3D0A5F1B7E2}}"
    UpgradeCode="{{2F8D4C6B-1A3E-4B7D-8C9F-0E5A6B3D1C4F}}"
    Name="Horizun Civil 3D MCP" Description="Horizun Civil 3D MCP bridge (Horizun Group), EIP fork: machine policy, and each change approved through EIP" Author="Horizun Group">
  <CompanyDetails Name="Horizun Group" Url="https://horizunhub.com" />
  <Components Description="Civil 3D 2026">
    <ComponentEntry AppName="HorizunCivil3DMcp" Version="{VERSION}" ModuleName="./Contents/2026/Horizun.Civil3D.dll"
        AppDescription="Horizun Civil 3D MCP bridge" AppType=".Net" LoadOnAutoCADStartup="True">
      <RuntimeRequirements OS="Win64" Platform="AutoCAD*" SeriesMin="R25.1" SeriesMax="R25.1" />
    </ComponentEntry>
  </Components>
</ApplicationPackage>
"""


def add_dir(z, src, dest):
    for root, _, files in os.walk(src):
        for f in sorted(files):
            if f.endswith(".pdb"):
                continue
            full = os.path.join(root, f)
            z.write(full, dest + "/" + os.path.relpath(full, src).replace("\\", "/"))


if os.path.exists(out):
    os.remove(out)
with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
    z.writestr("eip-mcp.json", json.dumps(manifest, indent=2))
    add_dir(z, server_dir, "server")
    bundle = "addin/Horizun.Civil3D.bundle"
    z.writestr(bundle + "/PackageContents.xml", contents)
    z.writestr(bundle + "/eip-plugin.json", json.dumps(plugin))
    add_dir(z, plugin_dir, bundle + "/Contents/2026")
    for f in ("LICENSE", "NOTICE"):
        z.write(os.path.join(REPO, f), "server/" + f)
        z.write(os.path.join(REPO, f), bundle + "/" + f)

with zipfile.ZipFile(out) as z:
    count = len(z.namelist())
print(out, os.path.getsize(out), "bytes,", count, "files, sha256", hashlib.sha256(open(out, "rb").read()).hexdigest())

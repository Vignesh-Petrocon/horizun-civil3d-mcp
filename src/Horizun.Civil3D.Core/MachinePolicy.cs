// -----------------------------------------------------------------------------
// Horizun Civil 3D MCP - machine policy (EIP fork).
//
// HKLM\SOFTWARE\Policies\HorizunCivil3DMcp, value ReadOnly (DWORD) = 1 makes this
// computer read-only for every user, whatever settings.json says, and keeps the
// C# escape hatch off. Only administrators can write under HKLM\SOFTWARE\Policies
// (Group Policy, Intune), so neither the person, the AI app nor the "Canal C#" /
// "Escritura completa" buttons can lift it.
//
// The server and the plug-in both apply it (Settings.Load). A key that exists but
// can't be read, or a ReadOnly value of the wrong type, fails closed to read-only.
// ReadOnly = 0, or no key, leaves settings.json in charge as upstream.
// -----------------------------------------------------------------------------
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Horizun.Civil3D.Core;

public enum MachinePolicyState
{
    /// <summary>No policy key, or ReadOnly = 0: settings.json decides.</summary>
    NotSet,
    /// <summary>ReadOnly = 1.</summary>
    ReadOnly,
    /// <summary>The key exists but couldn't be read as a DWORD: treated as read-only.</summary>
    Unreadable,
}

public sealed record MachinePolicy(MachinePolicyState State, string Detail)
{
    public const string KeyPath = @"SOFTWARE\Policies\HorizunCivil3DMcp";
    public const string ValueName = "ReadOnly";
    public static string Display => @"HKLM\" + KeyPath + " " + ValueName;

    public static readonly MachinePolicy None = new(MachinePolicyState.NotSet, "no machine policy");

    public bool ForcesReadOnly => State != MachinePolicyState.NotSet;

    /// <summary>Reads the policy from the 64-bit HKLM view. Never throws.</summary>
    public static MachinePolicy Read()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return None;
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(KeyPath, writable: false);
            if (key == null) return None;
            var value = key.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            return FromValue(value, value == null ? null : key.GetValueKind(ValueName));
        }
        catch (Exception e)
        {
            return new MachinePolicy(MachinePolicyState.Unreadable, Display + " could not be read (" + e.GetType().Name + ")");
        }
    }

    /// <summary>The rule, apart from the registry so it can be tested anywhere.</summary>
#pragma warning disable CA1416 // comparing an enum value; nothing here touches the registry
    public static MachinePolicy FromValue(object? value, RegistryValueKind? kind)
    {
        if (value == null) return None; // the key without the value: nothing set
        if (kind != RegistryValueKind.DWord || value is not int i)
            return new MachinePolicy(MachinePolicyState.Unreadable, Display + " is not a DWORD");
        return i switch
        {
            0 => None,
            1 => new MachinePolicy(MachinePolicyState.ReadOnly, Display + " = 1"),
            _ => new MachinePolicy(MachinePolicyState.Unreadable, Display + " = " + i + ", expected 0 or 1"),
        };
    }
#pragma warning restore CA1416
}

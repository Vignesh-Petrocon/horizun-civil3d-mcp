using Horizun.Civil3D.Core;
using Microsoft.Win32;

namespace Horizun.Civil3D.Core.Tests;

/// <summary>
/// EIP fork: HKLM\SOFTWARE\Policies\HorizunCivil3DMcp ReadOnly = 1 makes the computer read-only whatever settings.json,
/// the "Canal C#" or the "Escritura completa" switch say. A policy that can't be read fails closed.
/// </summary>
public class MachinePolicyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hz-policy-" + Guid.NewGuid().ToString("N"));
    private string PathFile => Path.Combine(_dir, "settings.json");
    private static readonly MachinePolicy On = MachinePolicy.FromValue(1, RegistryValueKind.DWord);

    public MachinePolicyTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Theory]
    [InlineData(null, null, MachinePolicyState.NotSet)]
    [InlineData(0, RegistryValueKind.DWord, MachinePolicyState.NotSet)]
    [InlineData(1, RegistryValueKind.DWord, MachinePolicyState.ReadOnly)]
    [InlineData(2, RegistryValueKind.DWord, MachinePolicyState.Unreadable)]
    [InlineData("1", RegistryValueKind.String, MachinePolicyState.Unreadable)]
    [InlineData(1L, RegistryValueKind.QWord, MachinePolicyState.Unreadable)]
    public void The_value_decides_the_state(object? value, RegistryValueKind? kind, MachinePolicyState expected) =>
        Assert.Equal(expected, MachinePolicy.FromValue(value, kind).State);

    [Theory]
    [InlineData("{\"permission_profile\":\"unsafe_code\",\"enable_execute_csharp\":true}")]
    [InlineData("{\"permission_profile\":\"full_write\"}")]
    [InlineData("{}")]
    [InlineData(null)] // no settings file: upstream's default is safe_write
    public void The_policy_wins_over_any_settings_file(string? file)
    {
        if (file != null) File.WriteAllText(PathFile, file);

        var s = Settings.Load(PathFile, On);

        Assert.Equal(PermissionProfile.ReadOnly, s.Profile);
        Assert.False(s.EnableExecuteCSharp);
        Assert.Null(s.Refusal("horizun_c3d_query", ToolEffect.Read));
        foreach (var effect in new[] { ToolEffect.SafeWrite, ToolEffect.FullWrite, ToolEffect.UnsafeCode })
            Assert.Contains("ask your IT administrator", s.Refusal("horizun_c3d_entities", effect));
        Assert.Contains("HorizunCivil3DMcp", s.Source);
    }

    [Fact]
    public void An_unreadable_policy_fails_closed()
    {
        File.WriteAllText(PathFile, "{\"permission_profile\":\"full_write\"}");
        var s = Settings.Load(PathFile, MachinePolicy.FromValue("yes", RegistryValueKind.String));

        Assert.Equal(PermissionProfile.ReadOnly, s.Profile);
        Assert.True(s.FailedClosed);
        Assert.NotNull(s.Refusal("horizun_c3d_entities", ToolEffect.SafeWrite));
    }

    [Fact]
    public void Without_the_policy_settings_json_decides_as_upstream()
    {
        File.WriteAllText(PathFile, "{\"permission_profile\":\"full_write\"}");
        var s = Settings.Load(PathFile, MachinePolicy.None);
        Assert.Equal(PermissionProfile.FullWrite, s.Profile);
        Assert.Null(s.Refusal("horizun_c3d_entities", ToolEffect.FullWrite));
    }

    [Fact]
    public void The_files_narrowing_still_applies_under_the_policy()
    {
        File.WriteAllText(PathFile, "{\"paused\":true,\"denied_tools\":[\"horizun_c3d_query\"]}");
        var s = Settings.Load(PathFile, On);
        Assert.True(s.Paused);
        Assert.Contains("horizun_c3d_query", s.DeniedTools);
        Assert.NotNull(s.Refusal("horizun_c3d_query", ToolEffect.Read));
    }

    [Fact]
    public void The_switches_write_nothing_and_stay_off_under_the_policy()
    {
        File.WriteAllText(PathFile, "{\"permission_profile\":\"read_only\"}");
        var before = File.ReadAllText(PathFile);

        Assert.False(CSharpChannel.IsOn(CSharpChannel.Enable(PathFile, On)));
        Assert.False(CSharpChannel.IsFullWriteOn(CSharpChannel.EnableFullWrite(PathFile, On)));
        Assert.Equal(before, File.ReadAllText(PathFile));
    }

    [Fact]
    public void Describe_names_the_policy()
    {
        var s = Settings.Load(PathFile, On);
        Assert.Equal(@"HKLM\SOFTWARE\Policies\HorizunCivil3DMcp ReadOnly = 1", (string?)s.Describe()["machine_policy"]);
        Assert.Null(Settings.Load(PathFile, MachinePolicy.None).Describe()["machine_policy"]);
    }

    [Fact]
    public void Reading_the_real_registry_never_throws()
    {
        var p = MachinePolicy.Read();
        Assert.NotNull(p.Detail);
    }
}

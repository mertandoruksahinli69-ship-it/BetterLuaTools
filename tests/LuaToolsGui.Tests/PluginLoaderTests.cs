using System.IO;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class PluginLoaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "BetterLuaTools-loader-tests", Guid.NewGuid().ToString("N"));
    private static string Native => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "winmm.dll");

    public PluginLoaderTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void CompanionIsRepairedAndRollbackRestoresTheExactPreviousFiles()
    {
        string proxy = Path.Combine(_root, "winmm.dll"), real = Path.Combine(_root, "winmm_real.dll");
        File.WriteAllText(proxy, "previous proxy");
        File.WriteAllText(real, "broken companion");
        var rollback = PluginInstallerService.ReplaceLoaderPair(Native, Native, Native, proxy, real);
        Assert.Equal(File.ReadAllBytes(Native), File.ReadAllBytes(real));
        Assert.Equal(File.ReadAllBytes(Native), File.ReadAllBytes(proxy));
        rollback();
        Assert.Equal("previous proxy", File.ReadAllText(proxy));
        Assert.Equal("broken companion", File.ReadAllText(real));
    }

    [Fact]
    public void LockedProxyRestoresCompanionWithoutLeavingPartialFiles()
    {
        string proxy = Path.Combine(_root, "winmm.dll"), real = Path.Combine(_root, "winmm_real.dll");
        File.WriteAllText(proxy, "locked proxy");
        File.WriteAllText(real, "old companion");
        using (File.Open(proxy, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Record.Exception(() => PluginInstallerService.ReplaceLoaderPair(Native, Native, Native, proxy, real));
            Assert.True(error is IOException or UnauthorizedAccessException);
        }
        Assert.Equal("locked proxy", File.ReadAllText(proxy));
        Assert.Equal("old companion", File.ReadAllText(real));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public void FreshInstallRollbackRemovesOnlyTheNewLoaderPair()
    {
        string proxy = Path.Combine(_root, "winmm.dll"), real = Path.Combine(_root, "winmm_real.dll");
        string lua = Path.Combine(_root, "730.lua");
        File.WriteAllText(lua, "preserve");
        var rollback = PluginInstallerService.ReplaceLoaderPair(Native, Native, Native, proxy, real);
        rollback();
        Assert.False(File.Exists(proxy));
        Assert.False(File.Exists(real));
        Assert.Equal("preserve", File.ReadAllText(lua));
    }

    [Fact]
    public void WrongArchitectureIsRejectedBeforeAnyDestinationChanges()
    {
        if (!Environment.Is64BitOperatingSystem) return;
        string x86 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "winmm.dll");
        Assert.NotEqual(PluginInstallerService.ReadMachine(Native), PluginInstallerService.ReadMachine(x86));
        Assert.Throws<InvalidDataException>(() => PluginInstallerService.ReplaceLoaderPair(Native, x86, Native,
            Path.Combine(_root, "winmm.dll"), Path.Combine(_root, "winmm_real.dll")));
        Assert.Empty(Directory.GetFiles(_root));
        Assert.Equal(x86, PluginInstallerService.SystemLibraryFor(x86, "winmm.dll"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

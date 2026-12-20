using BetterPetitPlanet.UpdateCore;
using BetterPetitPlanet.Updater;
using Microsoft.Win32;

namespace BetterPetitPlanet.Test;

public sealed class UninstallerTest : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "uninstall tests " + Guid.NewGuid().ToString("N"));

    public UninstallerTest()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void CreateApp()
    {
        foreach (var file in new[] { "BetterPetitPlanet.exe", "BetterPetitPlanet.dll", "BetterPetitPlanet.Updater.exe" })
            File.WriteAllText(Path.Combine(_root, file), "app");
    }

    [Fact]
    public void Parse_UninstallNeverStartsAnUpdateOrRelaunches()
    {
        var args = UpdaterArguments.Parse(["--target", _root, "--uninstall", "--wait-pid", "123", "--update", "--launch"]);
        Assert.True(args.IsUninstallMode);
        Assert.False(args.IsUpdateMode);
        Assert.False(args.LaunchAfterComplete);
        Assert.Equal(123, args.WaitPid);
        Assert.Equal(_root, args.TargetDirectory);
        Assert.Equal(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
            UpdaterArguments.Parse(["--uninstall"]).TargetDirectory);
        Assert.False(UpdaterArguments.Parse(["--update", "--pid", "42"]).IsUninstallMode);
        Assert.Equal(42, UpdaterArguments.Parse(["--update", "--pid", "42"]).WaitPid);
    }

    [Fact]
    public void ValidateTarget_RejectsProtectedAndIncompleteDirectories()
    {
        foreach (var path in new[]
        {
            Path.GetPathRoot(_root)!, Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), _root, ".", @"\\?\C:\", ""
        })
            Assert.Throws<InvalidOperationException>(() => UninstallPlan.ValidateTarget(path));

        CreateApp();
        Assert.Equal(_root, UninstallPlan.ValidateTarget(_root + Path.DirectorySeparatorChar));
        var plan = new UninstallPlan(_root, removeUserData: true);
        File.Delete(Path.Combine(_root, "BetterPetitPlanet.dll"));
        Assert.Throws<InvalidOperationException>(() => plan.RemoveFiles());
        Assert.True(File.Exists(Path.Combine(_root, "BetterPetitPlanet.exe")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemoveFiles_OnlyRemovesPersonalDataWithConsent(bool removeData)
    {
        CreateApp();
        string[] personal = ["config/preferences.json", "data/songs/test.json", "data/mihoyo_cookies.json"];
        string[] app = ["Assets/Models/test.bin", "zh-Hans/test.resources.dll", "runtimes/win-x64/native/test.dll",
            "BetterPetitPlanet.pdb", "BetterPetitPlanet.runtimeconfig.json", "BetterPetitPlanet.dll.old",
            "Dependency.dll", "createdump.exe", "DirectML.dll", "coreclr.dll"];
        foreach (var name in personal.Concat(app))
        {
            var path = Path.Combine(_root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "original");
        }

        File.WriteAllText(Path.Combine(_root, "BetterPetitPlanet.deps.json"),
            """{"targets":{"net8.0":{"lib":{"runtime":{"lib/net8.0/Dependency.dll":{}}}}}}""");
        var plan = removeData ? new UninstallPlan(_root, true) : new UninstallPlan(_root);
        plan.RemoveFiles();
        Assert.True(File.Exists(plan.UpdaterPath));
        File.Delete(plan.UpdaterPath); // Simulate the detached updater cleanup.
        Assert.Equal(removeData ? 0 : 2, Directory.GetFileSystemEntries(_root).Length);
        foreach (var name in personal)
        {
            var path = Path.Combine(_root, name);
            if (removeData) Assert.False(File.Exists(path));
            else Assert.Equal("original", File.ReadAllText(path));
        }
    }

    [Fact]
    public void RemoveFiles_LeavesUnrelatedFilesAlone()
    {
        CreateApp();
        Directory.CreateDirectory(Path.Combine(_root, "notes"));
        foreach (var file in new[] { "notes/test.txt", "unrelated.exe", "other.json", "private.dll" })
            File.WriteAllText(Path.Combine(_root, file), "keep");
        new UninstallPlan(_root, true).RemoveFiles();
        Assert.Equal(5, Directory.GetFileSystemEntries(_root).Length);
    }

    [Fact]
    public async Task WaitForExit_TimeoutAndCancellationAbortUninstall()
    {
        CreateApp();
        var plan = new UninstallPlan(_root);
        await Assert.ThrowsAsync<TimeoutException>(() =>
            plan.WaitForExitAsync(Environment.ProcessId, TimeSpan.FromMilliseconds(50), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            plan.WaitForExitAsync(Environment.ProcessId, TimeSpan.FromSeconds(1), new CancellationToken(true)));
        Assert.Equal(3, Directory.GetFiles(_root).Length);
    }

    [Fact]
    public void Registration_IsPerUserAndScopedToTheInstalledCopy()
    {
        CreateApp();
        var path = @"Software\BetterPetitPlanet.Test." + Guid.NewGuid().ToString("N");
        var windows = new WindowsInstallation(path);
        try
        {
            windows.Register(_root + Path.DirectorySeparatorChar, "v1.2.3");
            windows.Unregister(Path.Combine(_root, "different"));
            using (var key = Registry.CurrentUser.OpenSubKey(path))
            {
                Assert.NotNull(key);
                Assert.Equal("BetterPetitPlanet", key.GetValue("DisplayName"));
                Assert.Equal("1.2.3", key.GetValue("DisplayVersion"));
                Assert.NotNull(key.GetValue("Publisher"));
                Assert.Equal(_root, key.GetValue("InstallLocation"));
                Assert.Equal(Path.Combine(_root, "BetterPetitPlanet.exe"), key.GetValue("DisplayIcon"));
                Assert.Equal($"\"{_root}\\BetterPetitPlanet.Updater.exe\" --uninstall --target \"{_root}\"",
                    key.GetValue("UninstallString"));
                Assert.Equal(1, key.GetValue("NoModify"));
                Assert.Equal(1, key.GetValue("NoRepair"));
            }

            windows.Unregister(_root);
            windows.Register(_root, "1.2.4", updateOnly: true);
            using var removed = Registry.CurrentUser.OpenSubKey(path);
            Assert.Null(removed);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKey(path, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void NestedAppLayout_PreservesUserDataAndRemovesAppDirectory()
    {
        var nestedRoot = Path.Combine(_root, "nested-install");
        Directory.CreateDirectory(Path.Combine(nestedRoot, "app", "Assets"));
        Directory.CreateDirectory(Path.Combine(nestedRoot, "config"));
        Directory.CreateDirectory(Path.Combine(nestedRoot, "data"));
        File.WriteAllText(Path.Combine(nestedRoot, "BetterPetitPlanet.exe"), "launcher");
        File.WriteAllText(Path.Combine(nestedRoot, "Uninstall.exe"), "uninstaller");
        File.WriteAllText(Path.Combine(nestedRoot, "app", "BetterPetitPlanet.exe"), "app");
        File.WriteAllText(Path.Combine(nestedRoot, "app", "BetterPetitPlanet.dll"), "dll");
        File.WriteAllText(Path.Combine(nestedRoot, "config", "config.json"), "{}");
        File.WriteAllText(Path.Combine(nestedRoot, "data", "song.json"), "{}");

        var plan = new UninstallPlan(nestedRoot, removeUserData: false);
        Assert.True(plan.IsNestedLayout);
        Assert.Equal(Path.Combine(nestedRoot, "Uninstall.exe"), plan.UpdaterPath);

        plan.RemoveFiles();

        Assert.False(Directory.Exists(Path.Combine(nestedRoot, "app")));
        Assert.False(File.Exists(Path.Combine(nestedRoot, "BetterPetitPlanet.exe")));
        Assert.True(File.Exists(Path.Combine(nestedRoot, "Uninstall.exe")));
        Assert.True(File.Exists(Path.Combine(nestedRoot, "config", "config.json")));
        Assert.True(File.Exists(Path.Combine(nestedRoot, "data", "song.json")));
    }

    [Fact]
    public void UninstallExeName_DefaultsToUninstallModeWithoutArgs()
    {
        var parsed = UpdaterArguments.Parse([], executablePath: Path.Combine(_root, "Uninstall.exe"));
        Assert.True(parsed.IsUninstallMode);
        Assert.False(parsed.IsUpdateMode);

        var explicitUpdate = UpdaterArguments.Parse(["--update", "--target", _root], executablePath: Path.Combine(_root, "Uninstall.exe"));
        Assert.False(explicitUpdate.IsUninstallMode);
        Assert.True(explicitUpdate.IsUpdateMode);
    }

    [Fact]
    public void AppPathResolver_ResolveInstallRoot_UsesParentWhenRunningFromAppSubdir()
    {
        var nestedRoot = Path.Combine(_root, "resolver-check");
        var appDir = Path.Combine(nestedRoot, "app");
        Directory.CreateDirectory(appDir);
        File.WriteAllText(Path.Combine(nestedRoot, "BetterPetitPlanet.exe"), "launcher");

        Assert.Equal(nestedRoot, BetterPetitPlanet.Core.Config.AppPathResolver.ResolveInstallRoot(appDir, envOverride: null));
        Assert.Equal(appDir, BetterPetitPlanet.Core.Config.AppPathResolver.ResolveInstallRoot(appDir, envOverride: appDir));
    }
}

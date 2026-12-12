using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using Campground.Shared.Storage;
using Jellyfin.Plugin.Trailhead.Acme;
using Jellyfin.Plugin.Trailhead.Tests.Renewal;
using Jellyfin.Plugin.Trailhead.Tests.Wizard;
using Jellyfin.Plugin.Trailhead.Wizard;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Acme;

/// <summary>Which Let's Encrypt a build asks: staging unless the release workflow's switch is set.</summary>
public sealed class LetsEncryptTests
{
    [Fact]
    public void The_build_under_test_asks_staging()
    {
        // The tests build without the switch, as the gate and every local build do.
        Assert.Same(LetsEncrypt.Staging, LetsEncrypt.ForThisBuild);
        Assert.False(LetsEncrypt.ForThisBuild.IsProduction);
        Assert.Equal(AcmeEndpoints.Staging, LetsEncrypt.ForThisBuild.Directory);
        Assert.Equal("staging", typeof(LetsEncrypt).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "TrailheadLetsEncrypt").Value);
    }

    [Fact]
    public void Production_asks_the_real_directory_profile_and_root()
    {
        var p = LetsEncrypt.Production;
        Assert.True(p.IsProduction);
        Assert.Equal(new Uri("https://acme-v02.api.letsencrypt.org/directory"), p.Directory);
        Assert.Equal("classic", p.Profile);
        Assert.Equal("ISRG Root X1", p.Root);
        Assert.Equal("production", p.Folder);
    }

    [Fact]
    public void Staging_and_production_share_nothing()
    {
        var s = LetsEncrypt.Staging;
        var p = LetsEncrypt.Production;
        Assert.NotEqual(s.Directory, p.Directory);
        Assert.NotEqual(s.Root, p.Root);
        Assert.NotEqual(s.Folder, p.Folder);
        Assert.NotEqual(s.Name, p.Name);
    }

    [Fact]
    public async Task The_status_page_shows_the_test_note_only_for_staging()
    {
        await using var rig = await RunnerRig.StartAsync();
        Assert.True(StatusFor(rig, LetsEncrypt.Staging).TestCertificates);
        Assert.False(StatusFor(rig, LetsEncrypt.Production).TestCertificates);
        Assert.True(StatusFor(rig, null).TestCertificates);
    }

    [Fact]
    public void The_diagnostics_about_text_names_the_ca()
    {
        var at = new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);
        Assert.Contains("Let's Encrypt: production\n", WizardServices.AboutText("12.4.0", LetsEncrypt.Production, at), StringComparison.Ordinal);
        Assert.Contains("Let's Encrypt: staging (test certificates)\n", WizardServices.AboutText("12.4.0", LetsEncrypt.Staging, at), StringComparison.Ordinal);
    }

    // Null: the inputs as the plugin makes them when nothing says otherwise.
    private static StatusView StatusFor(RunnerRig rig, LetsEncrypt? ca)
    {
        var inputs = new StatusInputs
        {
            Config = () => rig.Config,
            Health = () => null,
            Stale = _ => false,
            StoredExpiry = () => null,
            EdgePort = () => 8443,
            LanAddress = () => null,
            Drift = rig.Network.Network.CheckDrift,
            JournalDamaged = () => false,
        };
        if (ca is not null)
        {
            inputs = new StatusInputs
            {
                Config = inputs.Config,
                Health = inputs.Health,
                Stale = inputs.Stale,
                StoredExpiry = inputs.StoredExpiry,
                EdgePort = inputs.EdgePort,
                LanAddress = inputs.LanAddress,
                Drift = inputs.Drift,
                JournalDamaged = inputs.JournalDamaged,
                Ca = ca,
            };
        }

        return StatusView.From(inputs, rig.Runner, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    }
}

/// <summary>The folders the real <see cref="CertificateServices"/> uses for each CA.</summary>
[Collection(RegistryCollection.Name)]
public sealed class LetsEncryptFolderTests : IDisposable
{
    private readonly TempFolder _folder = new();

    public LetsEncryptFolderTests() => CampgroundPaths.OverrideForTests(_folder.File("campground"));

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void Staging_and_production_keep_their_files_apart_and_the_default_is_staging()
    {
        var staging = Services(LetsEncrypt.Staging);
        var production = Services(LetsEncrypt.Production);
        var plain = Services(null);

        Assert.NotEqual(staging.CaFolder(), production.CaFolder());
        Assert.NotEqual(staging.CertificateFolder(), production.CertificateFolder());
        Assert.False(production.CertificateFolder().StartsWith(staging.CaFolder() + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        Assert.False(staging.CertificateFolder().StartsWith(production.CaFolder() + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(staging.CaFolder(), plain.CaFolder());
        Assert.Equal("production", Path.GetFileName(production.CaFolder()));
    }

    [Fact]
    public void A_built_manager_asks_the_chosen_ca()
    {
        Assert.Equal(AcmeEndpoints.Staging, BuiltDirectory(null));
        Assert.Equal(AcmeEndpoints.Production, BuiltDirectory(LetsEncrypt.Production));
    }

    private static Uri? BuiltDirectory(LetsEncrypt? ca)
    {
        using var services = Services(ca);
        using (services.Acquire(out var report))
        {
            Assert.Null(report);
        }

        return services.ActiveDirectory;
    }

    private static CertificateServices Services(LetsEncrypt? ca)
        => RenewalTestKit.Services(
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            new MutableSettings { Value = new ServiceSettings("tv.example.org", RenewalTestKit.Sealed(1, "key")) },
            new ServicesOverrides { Box = RenewalTestKit.Box(1), Ca = ca, RenewerFactory = () => new CannedRenewer(_ => throw new InvalidOperationException("never run here")) });
}

/// <summary>
/// The release switch itself: the plugin compiled the way the release workflow compiles it, then loaded and asked.
/// A copy of the source is built in a temp folder so this never touches the obj folder the gate is using.
/// Alone, after the parallel tests: run beside them, the builds' CPU load made a clock-pumping DNS test time out.
/// </summary>
[Collection(BuildCollection.Name)]
public sealed class LetsEncryptSwitchTests
{
    [Fact]
    public void The_production_switch_builds_a_plugin_that_asks_production()
    {
        using var work = new TempFolder();
        var (code, output, dll) = Build(work, "production");
        Assert.True(code == 0, "the build failed:\n" + output);

        var context = new AssemblyLoadContext("trailhead-production", isCollectible: true);
        try
        {
            var assembly = context.LoadFromAssemblyPath(dll);
            var type = assembly.GetType("Jellyfin.Plugin.Trailhead.Acme.LetsEncrypt", throwOnError: true)!;
            var ca = type.GetProperty("ForThisBuild", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            Assert.Equal("production", (string)type.GetProperty("Name", BindingFlags.Instance | BindingFlags.Public)!.GetValue(ca)!);
            Assert.Equal(AcmeEndpoints.Production, (Uri)type.GetProperty("Directory", BindingFlags.Instance | BindingFlags.Public)!.GetValue(ca)!);
            Assert.True((bool)type.GetProperty("IsProduction", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(ca)!);

            var marker = assembly.GetCustomAttributesData()
                .Where(a => a.AttributeType.FullName == typeof(AssemblyMetadataAttribute).FullName)
                .Select(a => (Key: (string?)a.ConstructorArguments[0].Value, Value: (string?)a.ConstructorArguments[1].Value))
                .Single(a => a.Key == "TrailheadLetsEncrypt");
            Assert.Equal("production", marker.Value);
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void A_misspelt_switch_fails_the_build_instead_of_building_staging()
    {
        using var work = new TempFolder();
        var (code, output, _) = Build(work, "prod");
        Assert.NotEqual(0, code);
        Assert.Contains("Use staging or production", output, StringComparison.Ordinal);
    }

    private static (int Code, string Output, string Dll) Build(TempFolder work, string value)
    {
        var repo = RepoRoot();
        foreach (var name in new[] { "Jellyfin.Plugin.Trailhead", "Campground.Shared" })
        {
            Copy(Path.Combine(repo, name), Path.Combine(work.Path, name));
        }

        var output = Path.Combine(work.Path, "out");
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = work.Path,
        };
        foreach (var arg in new[] { "build", Path.Combine(work.Path, "Jellyfin.Plugin.Trailhead", "Jellyfin.Plugin.Trailhead.csproj"), "-c", "Release", "-nologo", "-v", "q", "-o", output, "-p:TrailheadLetsEncrypt=" + value })
        {
            start.ArgumentList.Add(arg);
        }

        // The same Jellyfin package the gate built the tests against (tests/gate.sh passes it the same way).
        if (Environment.GetEnvironmentVariable("JELLYFIN_VERSION") is { Length: > 0 } jf)
        {
            start.ArgumentList.Add("-p:JellyfinVersion=" + jf);
        }

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(4)))
        {
            process.Kill(entireProcessTree: true);
            return (-1, "the build took more than 4 minutes", string.Empty);
        }

        return (process.ExitCode, stdout.Result + stderr.Result, Path.Combine(output, "Jellyfin.Plugin.Trailhead.dll"));
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Jellyfin.Plugin.Trailhead", "Jellyfin.Plugin.Trailhead.csproj")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("The repository root wasn't found above " + AppContext.BaseDirectory);
    }

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }

        foreach (var dir in Directory.EnumerateDirectories(from))
        {
            var name = Path.GetFileName(dir);
            if (name is "bin" or "obj")
            {
                continue;
            }

            Copy(dir, Path.Combine(to, name));
        }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BuildCollection
{
    public const string Name = "builds the plugin";
}

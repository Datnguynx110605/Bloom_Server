namespace Bloom.E2E.Tests;

/// <summary>Where the e2e stack is (deploy/e2e/docker-compose.yml) and its dev-only secrets (deploy/loadtest/loadtest.env).</summary>
public static class Stack
{
    private static readonly string? Url = Environment.GetEnvironmentVariable("BLOOM_E2E_URL");
    private static readonly Lazy<Dictionary<string, string>> EnvFile = new(ReadEnvFile);

    /// <summary>Skips the calling test when no stack was started. Call it first in every test that needs the stack.</summary>
    public static void Require()
    {
        if (string.IsNullOrEmpty(Url)) Assert.Skip("BLOOM_E2E_URL is not set: start the stack with deploy/e2e/run.sh");
    }

    public static Uri Gateway
    {
        get
        {
            Require();
            return new Uri(Url!);
        }
    }

    public static Uri Mailpit { get; } = new("http://127.0.0.1:8025");

    public static Uri Fakes { get; } = new("http://127.0.0.1:8090");

    /// <summary>Connection string of one service database, as the Postgres user of the dev compose file.</summary>
    public static string Postgres(string db) => $"Host=127.0.0.1;Port=55432;Database={db};Username=bloom;Password=bloom";

    /// <summary>A value of deploy/loadtest/loadtest.env, for example <c>LT_ADMIN_EMAIL</c>.</summary>
    public static string Env(string name) =>
        EnvFile.Value.TryGetValue(name, out var value) ? value : throw new InvalidOperationException($"{name} is not in deploy/loadtest/loadtest.env");

    private static Dictionary<string, string> ReadEnvFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Bloom.slnx"))) dir = dir.Parent;
        var path = Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Bloom.slnx not found above " + AppContext.BaseDirectory), "deploy", "loadtest", "loadtest.env");
        return File.ReadLines(path)
            .Where(l => l.Length > 0 && l[0] != '#' && l.Contains('='))
            .Select(l => l.Split('=', 2))
            .ToDictionary(p => p[0].Trim(), p => p[1].Trim().Trim('"'));
    }
}

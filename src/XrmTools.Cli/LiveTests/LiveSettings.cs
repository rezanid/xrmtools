using System.Runtime.CompilerServices;

[assembly: CollectionBehavior(DisableTestParallelization = true)]
[assembly: AssemblyFixture(typeof(XrmTools.Cli.LiveTests.LiveSandbox))]

namespace XrmTools.Cli.LiveTests;

/// <summary>The single dedicated sandbox these tests may contact. Any mismatch fails the run before tests execute.</summary>
public static class LiveSettings
{
    public const string OptInVariable = "XRMTOOLS_LIVE_TESTS";
    public const string MetricsVariable = "XRMTOOLS_LIVE_METRICS";
    public const string CredentialPrefix = "XRMTOOLS_TEST";
    public const string ProfileName = "xrmt-live";
    public const string SolutionUniqueName = "XrmToolsIntegration";
    public const string PublisherPrefix = "xrmt";
    public const string SkipReason =
        "Live Dataverse tests are opt-in. Set XRMTOOLS_LIVE_TESTS=1 and the XRMTOOLS_TEST_* credentials (docs/cli-v3/phase-2b-2b.md).";

    public static readonly Uri OrganizationUrl = new("https://sand-us-dyn-01.crm.dynamics.com/");
    public static readonly Guid OrganizationId = new("7a436fda-394e-f111-b31d-000d3a5cc332");

    public static readonly string[] CredentialVariables =
        [CredentialPrefix + "_CLIENT_ID", CredentialPrefix + "_TENANT_ID", CredentialPrefix + "_CLIENT_SECRET"];

    public static bool Enabled => Environment.GetEnvironmentVariable(OptInVariable) == "1";
}

public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        Skip = LiveSettings.SkipReason;
        SkipType = typeof(LiveSettings);
        SkipUnless = nameof(LiveSettings.Enabled);
    }
}

public sealed class LiveTheoryAttribute : TheoryAttribute
{
    public LiveTheoryAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        Skip = LiveSettings.SkipReason;
        SkipType = typeof(LiveSettings);
        SkipUnless = nameof(LiveSettings.Enabled);
    }
}

/// <summary>A live safeguard failed. The suite must stop rather than contact an unexpected environment.</summary>
public sealed class LiveSafetyException(string message) : Exception(message);

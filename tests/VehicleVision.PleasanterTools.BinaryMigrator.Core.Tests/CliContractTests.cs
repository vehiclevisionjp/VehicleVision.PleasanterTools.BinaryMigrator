using System.Globalization;
using System.Text.Json;
using VehicleVision.PleasanterTools.Core.Cli;
using VehicleVision.PleasanterTools.Core.Cli.Testing;

namespace VehicleVision.PleasanterTools.BinaryMigrator.Core.Tests;

/// <summary>偽の保管先で、接続せずにコマンドを実行する。</summary>
internal static class FakeCli
{
    public const string Secret = "pw-contract-secret";

    public static readonly string[] Migrate =
        ["migrate", "--from", "local", "--to", "azure", "--local-path", "x", "--azure-container", "c", "--azure-account-uri", "https://a.example"];

    private static readonly string ItemName = ObjectNames.Attachment(new string('A', 32));

    public static CliRunner Runner(ToolSpec tool) => (args, stdout, stderr, input, env, cancellationToken) =>
    {
        var output = new CliOutput(stdout, stderr, env, false, false);
        return MigrateCli.RejectDirectSecret(tool, args, output) is { } rejected
            ? Task.FromResult(rejected)
            : CliApplication.RunAsync(tool, MigrateCli.CreateHandlers(tool, CreatePlan), args, output, input, env, cancellationToken);
    };

    // 環境変数 FAKE が fail なら 1 件が失敗し、秘密を含む例外を投げる。invalid なら設定の誤り
    private static MigrationPlan CreatePlan(
        MigrateCommandOptions options, Func<string, string?> env, Func<TextReader> input, Func<string, string> readAllText)
    {
        var mode = env("FAKE");
        if (mode == "invalid")
        {
            throw new FatalMigrationException("The settings are not valid.");
        }
        var source = new FakeSource();
        source.Add(ItemName, TestData.Bytes(10, 1));
        if (mode == "fail")
        {
            source.OpenFailures[ItemName] = () => new InvalidOperationException("login failed: Password=" + Secret);
        }
        var redactor = new SecretRedactor();
        redactor.Add(Secret);
        return new MigrationPlan
        {
            Source = source,
            Sink = new FakeSink(),
            Redactor = redactor,
            Options = TestData.Fast() with { DryRun = options.DryRun },
        };
    }
}

public sealed class BinaryMigratorContractTests : CliContractTests
{
    protected override CliContract CreateContract()
    {
        var tool = CommandLine.CreateTool("0.0.0");
        var fail = new Dictionary<string, string> { ["FAKE"] = "fail" };
        return new CliContract
        {
            Name = CommandLine.ProgramName,
            Tool = tool,
            Run = FakeCli.Runner(tool),
            Scenarios =
            [
                new CliScenario { Name = "success", Args = FakeCli.Migrate, Outcome = CliOutcome.Success, RequiresOkLine = true },
                new CliScenario { Name = "dry run", Args = [.. FakeCli.Migrate, "--dry-run"], Outcome = CliOutcome.Success, RequiresOkLine = true },
                new CliScenario { Name = "success json", Args = [.. FakeCli.Migrate, "--json"], Outcome = CliOutcome.Success, Json = CliJsonKind.Result, Command = "migrate" },
                new CliScenario { Name = "item failure", Args = FakeCli.Migrate, Environment = fail, Outcome = CliOutcome.Failed, Secrets = [FakeCli.Secret] },
                new CliScenario
                {
                    Name = "item failure json",
                    Args = [.. FakeCli.Migrate, "--json"],
                    Environment = fail,
                    Outcome = CliOutcome.Failed,
                    Json = CliJsonKind.Result,
                    Command = "migrate",
                    Secrets = [FakeCli.Secret],
                },
                new CliScenario
                {
                    Name = "invalid settings json",
                    Args = [.. FakeCli.Migrate, "--json"],
                    Environment = new Dictionary<string, string> { ["FAKE"] = "invalid" },
                    Outcome = CliOutcome.UsageError,
                    Json = CliJsonKind.Result,
                    Command = "migrate",
                },
                new CliScenario
                {
                    Name = "direct connection string json",
                    Args = [.. FakeCli.Migrate, "--json", "--rds-connection-string=Password=" + FakeCli.Secret],
                    Outcome = CliOutcome.UsageError,
                    Json = CliJsonKind.Result,
                    Command = "migrate",
                    Secrets = [FakeCli.Secret],
                },
                new CliScenario { Name = "interrupted", Args = FakeCli.Migrate, Outcome = CliOutcome.Interrupted },
                new CliScenario { Name = "interrupted json", Args = [.. FakeCli.Migrate, "--json"], Outcome = CliOutcome.Interrupted, Json = CliJsonKind.Result, Command = "migrate" },
            ],
            ArgumentForms =
            [
                new CliArgumentForms
                {
                    Name = "names",
                    Forms =
                    [
                        FakeCli.Migrate,
                        ["migrate", "--from=local", "-to:azure", "/local-path", "x", "--AZURE-CONTAINER=c", "/azure-account-uri:https://a.example"],
                    ],
                },
            ],
        };
    }
}

public sealed class MigrateCliOutputTests
{
    private static async Task<(int Code, string Stdout, string Stderr)> RunAsync(string[] args, string? fake = null)
    {
        var tool = CommandLine.CreateTool("0.0.0");
        using var stdout = new StringWriter(CultureInfo.InvariantCulture);
        using var stderr = new StringWriter(CultureInfo.InvariantCulture);
        var code = await FakeCli.Runner(tool)(args, stdout, stderr, TextReader.Null, name => name == "FAKE" ? fake : null, CancellationToken.None);
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public async Task 一件ごとの行は_stderr_で_要約は_stdout()
    {
        var (code, stdout, stderr) = await RunAsync(FakeCli.Migrate);

        Assert.Equal(0, code);
        Assert.Contains("[1] COPIED", stderr);
        Assert.DoesNotContain("[1] COPIED", stdout);
        Assert.Contains("Copied           : 1", stdout);
        Assert.Contains("[OK] All succeeded.", stdout);
        Assert.Contains("BinaryStorage.json was not modified", stdout);
    }

    [Fact]
    public async Task quiet_は成功した件の行を出さず_失敗は出す()
    {
        Assert.DoesNotContain("COPIED", (await RunAsync([.. FakeCli.Migrate, "--quiet"])).Stderr);
        Assert.Contains("[ERROR] [1] FAILED", (await RunAsync([.. FakeCli.Migrate, "--quiet"], "fail")).Stderr);
    }

    [Fact]
    public async Task json_は件数と失敗を持つ()
    {
        var (code, stdout, _) = await RunAsync([.. FakeCli.Migrate, "--json"], "fail");

        Assert.Equal(1, code);
        using var document = JsonDocument.Parse(stdout);
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("examined").GetInt32());
        Assert.Equal(1, root.GetProperty("failed").GetInt32());
        var error = Assert.Single(root.GetProperty("errors").EnumerateArray());
        Assert.Equal(MigrateCli.ItemFailedCode, error.GetProperty("code").GetString());
        Assert.StartsWith("Attachments/", error.GetProperty("path").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task 接続文字列の直書きは_代わりの渡し方を示して_2()
    {
        var (code, stdout, stderr) = await RunAsync(["migrate", "/azure-connection-string:AccountKey=leak-value"]);

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.Contains("--azure-connection-string-file", stderr);
        Assert.DoesNotContain("leak-value", stderr);
    }
}

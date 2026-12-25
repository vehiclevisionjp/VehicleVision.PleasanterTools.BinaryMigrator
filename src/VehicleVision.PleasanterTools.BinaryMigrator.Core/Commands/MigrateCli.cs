using System.Text.Json;
using VehicleVision.PleasanterTools.Core.Cli;
using VehicleVision.PleasanterTools.Core.Contracts;

namespace VehicleVision.PleasanterTools.BinaryMigrator.Core;

/// <summary>解析済みの指定から移行の一式を作る関数（既定は <see cref="MigrationPlan.Create"/>。テストで差し替える）。</summary>
public delegate MigrationPlan MigrationPlanFactory(
    MigrateCommandOptions options,
    Func<string, string?> getEnvironmentVariable,
    Func<TextReader> openStandardInput,
    Func<string, string> readAllText);

/// <summary>
/// コマンドの実行。進行（1 件ごとの行・再試行・指定の確認）は stderr、最後の要約は stdout へ出す。
/// <c>--json</c> のときの stdout は、結果の枠の JSON 1 行だけ。
/// 出力する文字列は、秘密を伏せてから ASCII にする。
/// </summary>
public static class MigrateCli
{
    /// <summary>1 件の失敗の <c>--json</c> のエラーコード。</summary>
    public const string ItemFailedCode = "ItemFailed";

    /// <summary>途中で止めたときの <c>--json</c> のエラーコード。</summary>
    public const string StoppedCode = "Stopped";

    /// <summary>コマンド名からハンドラーへの対応。</summary>
    public static IReadOnlyDictionary<string, CommandHandler> CreateHandlers(ToolSpec tool, MigrationPlanFactory? createPlan = null)
    {
        var factory = createPlan ?? MigrationPlan.Create;
        return new Dictionary<string, CommandHandler>(StringComparer.Ordinal)
        {
            [CommandLine.MigrateCommandName] = (context, cancellationToken) => MigrateAsync(context, factory, cancellationToken),
            [CompletionCommand.Name] = CompletionCommand.CreateHandler(tool),
        };
    }

    /// <summary>
    /// 接続文字列を引数へ直接書いた指定を、代わりの渡し方を示して拒む。該当しなければ null（通常の実行へ進む）。
    /// ヘルプ・版の指定があるときは、そちらを優先する。
    /// </summary>
    public static int? RejectDirectSecret(ToolSpec tool, IReadOnlyList<string> args, CliOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var parsed = CommandLineParser.Parse(tool, args, _ => null);
        if (parsed.Outcome != ParseOutcome.Error || CommandLine.FindDirectSecretError(args) is not { } message)
        {
            return null;
        }
        output.Error(message);
        output.Progress($"Run '{tool.Name} --help' for usage.");
        if (parsed.JsonRequested)
        {
            output.WriteJson(
                parsed.CommandName ?? tool.Name,
                false,
                ExitCodeValues.UsageError,
                [new CliIssue(ErrorCodes.Usage, message)],
                []);
        }
        return ExitCodeValues.UsageError;
    }

    private static async Task<int> MigrateAsync(CommandContext context, MigrationPlanFactory createPlan, CancellationToken cancellationToken)
    {
        var options = CommandLine.Bind(context.Options, context.GetEnvironmentVariable);
        var json = context.Options.Flag(StandardOptions.JsonName);
        var output = context.Output;

        MigrationPlan plan;
        try
        {
            plan = createPlan(options, context.GetEnvironmentVariable, () => context.Input, File.ReadAllText);
        }
        catch (FatalMigrationException ex)
        {
            // 始める前に分かる設定の誤り
            throw new UsageException(ReportFormatter.ToAscii(ex.Message));
        }

        string Safe(string text) => ReportFormatter.ToAscii(plan.Redactor.Redact(text));

        output.Progress(Safe("Source      : " + plan.Source.DisplayName));
        output.Progress(Safe("Destination : " + plan.Sink.DisplayName));
        output.Progress(Safe("Types       : " + string.Join(", ", options.Types)));
        output.Progress(Safe("Parallel    : " + options.Parallel));
        output.Progress(options.DryRun
            ? "Mode        : DRY RUN (nothing is written or deleted)"
            : options.DeleteSource
                ? "Mode        : COPY, VERIFY, then DELETE THE SOURCE (confirmed by --yes)"
                : "Mode        : COPY and VERIFY (the source is kept)");

        MigrationReport report;
        try
        {
            var migrator = new Migrator(plan.Source, plan.Sink, plan.Options, new CliReporter(output, plan.Redactor, options.Quiet));
            report = await migrator.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            throw new UsageException(Safe(ex.Message));
        }

        var exitCode = cancellationToken.IsCancellationRequested ? ExitCodeValues.Interrupted
            : report.Succeeded ? ExitCodeValues.Success
            : ExitCodeValues.Failure;

        var stopped = report.Aborted ? Safe(report.AbortReason ?? "unknown reason") : null;
        if (!json)
        {
            foreach (var line in ReportFormatter.FormatSummary(report))
            {
                output.Result(Safe(line));
            }
        }
        if (stopped is not null)
        {
            output.Error("STOPPED: " + stopped + " (the remaining objects were not processed)");
        }
        if (exitCode != ExitCodeValues.Success)
        {
            output.Error("Not all succeeded. Fix the problems above and run again (finished items are skipped).");
        }

        if (json)
        {
            var errors = report.Failures
                .Select(f => new CliIssue(ItemFailedCode, Safe(f.Error ?? "unknown error"), Safe(f.Item.ObjectName)))
                .ToList();
            if (stopped is not null)
            {
                errors.Add(new CliIssue(StoppedCode, stopped));
            }
            else if (errors.Count == 0 && exitCode != ExitCodeValues.Success)
            {
                errors.Add(new CliIssue(StoppedCode, "Interrupted."));
            }
            output.WriteJson(
                CommandLine.MigrateCommandName,
                exitCode == ExitCodeValues.Success,
                exitCode,
                errors,
                [],
                writer => WriteFields(writer, options, report));
        }
        else
        {
            if (exitCode == ExitCodeValues.Success)
            {
                output.Ok("All succeeded.");
            }
            if (!report.DryRun)
            {
                output.Info("Pleasanter's BinaryStorage.json was not modified. Switch its Provider yourself after you have verified the destination.");
            }
        }
        return exitCode;
    }

    private static void WriteFields(Utf8JsonWriter writer, MigrateCommandOptions options, MigrationReport report)
    {
        writer.WriteString("from", options.From.ToString().ToLowerInvariant());
        writer.WriteString("to", options.To.ToString().ToLowerInvariant());
        writer.WriteBoolean("dryRun", report.DryRun);
        writer.WriteBoolean("deleteSource", report.DeleteSource);
        writer.WriteNumber("examined", report.Total);
        writer.WriteNumber("copied", report.Copied);
        writer.WriteNumber("skipped", report.Skipped);
        writer.WriteNumber("failed", report.Failed);
        writer.WriteNumber("sourceDeleted", report.SourceDeleted);
        writer.WriteNumber("bytesCopied", report.BytesCopied);
        writer.WriteNumber("wouldCopy", report.PlannedCopy);
        writer.WriteNumber("wouldSkip", report.PlannedSkip);
    }
}

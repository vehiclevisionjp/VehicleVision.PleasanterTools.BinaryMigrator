using VehicleVision.PleasanterTools.Core.Cli;

namespace VehicleVision.PleasanterTools.BinaryMigrator.Core;

/// <summary>
/// コマンドと引数の定義。解析・ヘルプ・使い方の誤りは、製品群で共通の <c>Core.Cli</c> が行う。
/// ここでは定義と、解析した指定の検査だけを持つ。検査は純粋な処理で、環境変数は関数で受け取る。ファイル・標準入力の中身はここでは読まない。
/// 出力する文字列は英語（Azure の Kudu の Debug console で日本語が化けるため）。
/// </summary>
public static class CommandLine
{
    public const string ProgramName = "binary-migrator";

    public const string MigrateCommandName = "migrate";

    /// <summary>ツールの定義（ヘルプ・解析・補完の元）。</summary>
    /// <param name="version">版。<c>--version</c> に出る。</param>
    public static ToolSpec CreateTool(string version) => new(
        ProgramName,
        "Move Pleasanter binaries (attachments and images) between Rds, Local and AzureBlob.",
        version,
        [
            new CommandSpec(MigrateCommandName, "Copy binaries and verify them. The source is kept unless --delete-source.",
            [
                Value("from", "Source storage: rds, local or azure.") with { Required = true, ValueName = "KIND", Values = ["rds", "local", "azure"] },
                Value("to", "Destination storage: local or azure (writing to Rds is not supported).") with { Required = true, ValueName = "KIND", Values = ["local", "azure"] },
                Flag("dry-run", "Show what would be done; write and delete nothing. Try this first."),
                Flag("delete-source", "Delete the source after a verified copy (size and SHA-256). Back up first. Requires --yes."),
                StandardOptions.Yes with { Description = "Confirm --delete-source." },
                Value("types", "Comma-separated: attachments,images,siteimage,tenantimage (default: all).") with { ValueName = "LIST" },
                Value("parallel", "Concurrent copies, 1-16 (default: 1, serial).") with { ValueName = "N" },
                Value("max-retries", "Retries for transient failures, 0-10 (default: 3).") with { ValueName = "N" },
                Flag("quiet", "Do not print one line per successful item."),
                Value("rds-dbms", "Rds DBMS: sqlserver, postgresql or mysql.") with
                {
                    ValueName = "NAME",
                    Values = ["sqlserver", "postgresql", "mysql"],
                    EnvironmentVariable = EnvironmentNames.RdsDbms,
                },
                File(
                    "rds-connection-string-file",
                    "Read the Rds connection string from a file (default: env " + EnvironmentNames.RdsConnectionString
                    + "; for --delete-source, env " + EnvironmentNames.RdsWriteConnectionString + " may name a login that can UPDATE)."),
                Flag("rds-connection-string-stdin", "Read the Rds connection string from standard input."),
                File("local-path", "Root folder of the binary storage.") with { ValueName = "DIR", EnvironmentVariable = EnvironmentNames.LocalPath },
                Value("azure-container", "Azure container name.") with { ValueName = "NAME", EnvironmentVariable = EnvironmentNames.AzureContainer },
                Value("azure-account-uri", "Azure storage account URI (authenticates with DefaultAzureCredential).") with
                {
                    ValueName = "URI",
                    EnvironmentVariable = EnvironmentNames.AzureAccountUri,
                },
                File(
                    "azure-connection-string-file",
                    "Read the Azure connection string from a file (default: env " + EnvironmentNames.AzureConnectionString + ")."),
                Flag("azure-connection-string-stdin", "Read the Azure connection string from standard input."),
            ]),
            CompletionCommand.Spec,
        ],
        [StandardOptions.Json]);

    /// <summary>
    /// 接続文字列を引数へ直接書く指定があれば、その理由を返す。共通部品の「未知のオプション」より詳しく、代わりの渡し方を案内する。
    /// 値は返さない。
    /// </summary>
    public static string? FindDirectSecretError(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        foreach (var token in args.TakeWhile(a => a != "--"))
        {
            var body = token.StartsWith("--", StringComparison.Ordinal) ? token[2..]
                : token.Length > 1 && token[0] is '-' or '/' ? token[1..]
                : null;
            if (body is null)
            {
                continue;
            }
            var name = body.Split('=', ':')[0].ToLowerInvariant();
            if (name is "rds-connection-string" or "azure-connection-string")
            {
                return $"--{name} is not supported: a connection string on the command line exposes the password. "
                    + $"Use --{name}-file, --{name}-stdin, or the environment variable.";
            }
        }
        return null;
    }

    /// <summary>解析した <c>migrate</c> の指定を検査して、実行条件にする。</summary>
    /// <exception cref="UsageException">指定の誤り。</exception>
    public static MigrateCommandOptions Bind(ParsedOptions options, Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        // --from / --to
        if (!TryParseKind(options.Value("from")!, out var from))
        {
            throw new UsageException("Option --from must be rds, local or azure.");
        }
        var toText = options.Value("to")!;
        if (toText.Equals("rds", StringComparison.OrdinalIgnoreCase))
        {
            throw new UsageException("Writing to Rds is not supported. The destination must be local or azure.");
        }
        if (!TryParseKind(toText, out var to))
        {
            throw new UsageException("Option --to must be local or azure.");
        }
        if (from == to)
        {
            throw new UsageException("--from and --to must differ.");
        }

        // 数値と種別
        var parallel = options.Int32("parallel", 1, 16, 1);
        var maxRetries = options.Int32("max-retries", 0, 10, 3);
        IReadOnlyList<BinaryGroup> types = BinaryGroups.All;
        if (options.Value("types") is { } typesText && !BinaryGroups.TryParse(typesText, out types, out var typesError))
        {
            throw new UsageException(ReportFormatter.ToAscii(typesError!));
        }

        // 保管先ごとの指定（引数が環境変数より優先。空白だけの引数は指定なしとして環境変数を使う）
        string? Value(string option, string environmentName)
            => NullIfBlank(options.Value(option)) ?? NullIfBlank(getEnvironmentVariable(environmentName));

        RdsDbms? dbms = null;
        var rdsSecret = SecretSource.None;
        var rdsStdin = options.Flag("rds-connection-string-stdin");
        var azureStdin = options.Flag("azure-connection-string-stdin");
        var rdsFile = options.Value("rds-connection-string-file");
        var azureFile = options.Value("azure-connection-string-file");

        if (from == StorageKind.Rds)
        {
            var dbmsText = Value("rds-dbms", EnvironmentNames.RdsDbms)
                ?? throw new UsageException("The Rds DBMS is required: --rds-dbms sqlserver|postgresql|mysql (or env " + EnvironmentNames.RdsDbms + ").");
            if (!RdsDbmsNames.TryParse(dbmsText, out var parsedDbms))
            {
                throw new UsageException("Option --rds-dbms must be sqlserver, postgresql or mysql.");
            }
            dbms = parsedDbms;
            if (rdsFile is not null && rdsStdin)
            {
                throw new UsageException("Use only one of --rds-connection-string-file and --rds-connection-string-stdin.");
            }
            if (rdsFile is null && !rdsStdin && NullIfBlank(getEnvironmentVariable(EnvironmentNames.RdsConnectionString)) is null)
            {
                throw new UsageException(
                    "The Rds connection string is required: set env " + EnvironmentNames.RdsConnectionString
                    + ", or use --rds-connection-string-file / --rds-connection-string-stdin.");
            }
            rdsSecret = new SecretSource(rdsFile, rdsStdin);
        }

        string? localPath = null;
        if (from == StorageKind.Local || to == StorageKind.Local)
        {
            localPath = Value("local-path", EnvironmentNames.LocalPath)
                ?? throw new UsageException("The local folder is required: --local-path <dir> (or env " + EnvironmentNames.LocalPath + ").");
        }

        string? azureUri = null;
        string? azureContainer = null;
        var azureSecret = SecretSource.None;
        if (from == StorageKind.Azure || to == StorageKind.Azure)
        {
            azureContainer = Value("azure-container", EnvironmentNames.AzureContainer)
                ?? throw new UsageException("The Azure container is required: --azure-container <name> (or env " + EnvironmentNames.AzureContainer + ").");
            azureUri = Value("azure-account-uri", EnvironmentNames.AzureAccountUri);
            if (azureFile is not null && azureStdin)
            {
                throw new UsageException("Use only one of --azure-connection-string-file and --azure-connection-string-stdin.");
            }
            var hasConnectionString = azureFile is not null
                || azureStdin
                || NullIfBlank(getEnvironmentVariable(EnvironmentNames.AzureConnectionString)) is not null;
            if (!hasConnectionString && azureUri is null)
            {
                throw new UsageException(
                    "Azure access is required: --azure-account-uri <uri> (DefaultAzureCredential), "
                    + "or a connection string via env " + EnvironmentNames.AzureConnectionString + " / --azure-connection-string-file / --azure-connection-string-stdin.");
            }
            azureSecret = new SecretSource(azureFile, azureStdin);
        }

        if (rdsStdin && azureStdin)
        {
            throw new UsageException("Standard input can supply only one connection string. Use a file or an environment variable for the other.");
        }

        var dryRun = options.Flag("dry-run");
        var deleteSource = options.Flag("delete-source");
        var yes = options.Flag(StandardOptions.YesName);
        if (deleteSource && !dryRun && !yes)
        {
            throw new UsageException(
                "--delete-source DELETES the source after each verified copy"
                + (from == StorageKind.Rds ? " (Rds: sets the column to NULL)" : string.Empty)
                + ". Back up first and run --dry-run to review. Add --yes to confirm.");
        }

        return new MigrateCommandOptions
        {
            From = from,
            To = to,
            DryRun = dryRun,
            DeleteSource = deleteSource,
            Yes = yes,
            Quiet = options.Flag("quiet"),
            Parallel = parallel,
            MaxRetries = maxRetries,
            Types = types,
            RdsDbms = dbms,
            RdsConnectionString = rdsSecret,
            LocalPath = localPath,
            AzureAccountUri = azureUri,
            AzureContainer = azureContainer,
            AzureConnectionString = azureSecret,
        };
    }

    private static OptionSpec Flag(string name, string description) => new() { Name = name, Description = description };

    private static OptionSpec Value(string name, string description) =>
        new() { Name = name, Description = description, Kind = OptionKind.Value };

    private static OptionSpec File(string name, string description) =>
        Value(name, description) with { ValueName = "PATH", ValueCompletion = OptionValueCompletion.File };

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool TryParseKind(string text, out StorageKind kind)
    {
        switch (text.Trim().ToLowerInvariant())
        {
            case "rds":
                kind = StorageKind.Rds;
                return true;
            case "local":
                kind = StorageKind.Local;
                return true;
            case "azure" or "azureblob":
                kind = StorageKind.Azure;
                return true;
            default:
                kind = default;
                return false;
        }
    }
}

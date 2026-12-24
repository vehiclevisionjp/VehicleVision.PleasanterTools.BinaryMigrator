using VehicleVision.PleasanterTools.Core.Cli;

namespace VehicleVision.PleasanterTools.BinaryMigrator.Core;

/// <summary>製品群で共通の書式と補完のための定義（実際の解析は <see cref="CommandLine"/>）。</summary>
internal static class CommonSyntax
{
    public static ToolSpec Tool(string version) => new(
        CommandLine.ProgramName,
        "Move Pleasanter binaries between Rds, Local and AzureBlob.",
        version,
        [
            new CommandSpec("migrate", "Copy binaries and verify them.",
            [
                Value("from", "Source storage.") with { Values = ["rds", "local", "azure"] },
                Value("to", "Destination storage.") with { Values = ["local", "azure"] },
                Flag("dry-run", "Show what would be done; write nothing."),
                Flag("delete-source", "Delete the source after a verified copy."),
                Flag("yes", "Confirm --delete-source.") with { ShortName = "y" },
                Value("types", "Comma-separated binary types."),
                Value("parallel", "Concurrent copies."),
                Value("max-retries", "Retries for transient failures."),
                Flag("quiet", "Do not print one line per successful item."),
                Value("rds-dbms", "Rds DBMS.") with { Values = ["sqlserver", "postgresql", "mysql"] },
                File("rds-connection-string-file", "Read the Rds connection string from a file."),
                Flag("rds-connection-string-stdin", "Read the Rds connection string from standard input."),
                File("local-path", "Root folder of the binary storage."),
                Value("azure-container", "Azure container name."),
                Value("azure-account-uri", "Azure storage account URI."),
                File("azure-connection-string-file", "Read the Azure connection string from a file."),
                Flag("azure-connection-string-stdin", "Read the Azure connection string from standard input."),
            ]),
        ]);

    private static OptionSpec Flag(string name, string description) => new() { Name = name, Description = description };

    private static OptionSpec Value(string name, string description) =>
        new() { Name = name, Description = description, Kind = OptionKind.Value };

    private static OptionSpec File(string name, string description) =>
        Value(name, description) with { ValueCompletion = OptionValueCompletion.File };
}

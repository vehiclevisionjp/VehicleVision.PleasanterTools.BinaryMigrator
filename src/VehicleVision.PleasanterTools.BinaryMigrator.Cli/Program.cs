using System.Reflection;
using VehicleVision.PleasanterTools.BinaryMigrator.Core;
using VehicleVision.PleasanterTools.Core.Cli;

// コンソールへ出す文字列は英語（Azure の Kudu の Debug console では日本語が化けるため）。
// 終了コード: 0 = 全件成功 / 1 = 失敗あり・途中で停止 / 2 = 引数・設定の誤り / 130 = 中断
var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
var tool = CommandLine.CreateTool(version);

if (MigrateCli.RejectDirectSecret(tool, args, CliOutput.ForConsole()) is { } rejected)
{
    return rejected;
}

// Ctrl+C は、1 回目で安全に止め、2 回目ですぐ終了する（どちらも 130）
return await CliApplication.RunWithConsoleAsync(tool, MigrateCli.CreateHandlers(tool), args);

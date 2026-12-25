using VehicleVision.PleasanterTools.Core.Cli;

namespace VehicleVision.PleasanterTools.BinaryMigrator.Core;

/// <summary>
/// 進み具合を stderr へ出す（失敗した件は <c>[ERROR]</c>、再試行は <c>[WARN]</c>）。
/// <c>--quiet</c> のときは、成功した件の行を出さない。秘密を伏せ、ASCII 以外を <c>?</c> にする。
/// </summary>
internal sealed class CliReporter : IMigrationReporter
{
    private readonly CliOutput _output;
    private readonly SecretRedactor _redactor;
    private readonly bool _quiet;

    public CliReporter(CliOutput output, SecretRedactor redactor, bool quiet)
    {
        _output = output;
        _redactor = redactor;
        _quiet = quiet;
    }

    public void ItemCompleted(long sequence, ItemResult result)
    {
        if (result.Outcome == ItemOutcome.Failed)
        {
            _output.Error(Safe(ReportFormatter.FormatItem(sequence, result)));
        }
        else if (!_quiet)
        {
            _output.Progress(Safe(ReportFormatter.FormatItem(sequence, result)));
        }
    }

    public void Retrying(string objectName, int attempt, int maxRetries, string reason)
        => _output.Warn(Safe(ReportFormatter.FormatRetry(objectName, attempt, maxRetries, reason)));

    private string Safe(string text) => ReportFormatter.ToAscii(_redactor.Redact(text));
}

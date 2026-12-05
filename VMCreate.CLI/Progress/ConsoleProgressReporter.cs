using Spectre.Console;
using System;

namespace VMCreate.CLI.Progress
{
    /// <summary>
    /// Renders VM creation progress as a live Spectre.Console table with phase rows.
    /// Used when output is an interactive terminal (--format text).
    /// </summary>
    public class ConsoleProgressReporter : IProgress<CreateVMProgressInfo>
    {
        private readonly Table _table;
        private readonly LiveDisplayContext _ctx;
        private string _currentPhase = string.Empty;

        // Called once by the factory after starting the live display
        internal ConsoleProgressReporter(Table table, LiveDisplayContext ctx)
        {
            _table = table;
            _ctx = ctx;
        }

        public void Report(CreateVMProgressInfo value)
        {
            if (value == null) return;

            // Phase is a typed VmDeploymentPhase enum since the progress contract
            // was made strongly-typed; format the invariant name for display.
            string phase = value.Phase.ToString();
            string pct = value.ProgressPercentage > 0 ? $" {value.ProgressPercentage}%" : string.Empty;
            string speed = value.DownloadSpeed > 0 ? $"  [grey]{value.DownloadSpeed:F1} MB/s[/]" : string.Empty;
            string uri = !string.IsNullOrEmpty(value.URI) && value.ProgressPercentage == 0
                ? $"  [grey]{Markup.Escape(value.URI)}[/]"
                : string.Empty;

            if (phase != _currentPhase && !string.IsNullOrEmpty(phase))
            {
                _currentPhase = phase;
                _table.AddRow(
                    $"[yellow]→[/] [bold]{Markup.Escape(phase)}[/]",
                    string.Empty);
            }

            // Update the last row with current progress
            if (_table.Rows.Count > 0)
            {
                string status = phase == "Done"
                    ? "[green]✓[/]"
                    : $"[yellow]→[/] [bold]{Markup.Escape(phase)}[/]";

                string detail = $"{pct}{speed}{uri}".Trim();
                if (!string.IsNullOrEmpty(value.StepDetail))
                {
                    // A long-running step's own progress (e.g. the system
                    // package update): name it, then what it is doing.
                    string step = string.IsNullOrEmpty(value.StepName) ? string.Empty : $"{value.StepName}: ";
                    detail = $"{pct} [grey]{Markup.Escape(step + value.StepDetail)}[/]".Trim();
                }

                _table.UpdateCell(_table.Rows.Count - 1, 0, status);
                _table.UpdateCell(_table.Rows.Count - 1, 1, detail);
            }

            _ctx.Refresh();
        }
    }
}

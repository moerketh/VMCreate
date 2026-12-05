using Microsoft.Extensions.Logging;
using System.Threading;
using System.Threading.Tasks;

namespace VMCreate
{
    /// <summary>
    /// Progress of the running customization step, shown on its deployment
    /// card (GUI) and next to its name (CLI).
    /// </summary>
    public interface IStepProgress
    {
        /// <summary>
        /// Report what the step is doing now (e.g. "Downloading 1.1 of
        /// 2.4 GB") and how far along it is, 0-100.
        /// </summary>
        void Report(string detail, int percent);
    }

    /// <summary>
    /// A step that reports its own progress while it runs. The executor calls
    /// this overload instead of <see cref="ICustomizationStep.ExecuteAsync"/>;
    /// steps without long-running work need not implement it.
    /// </summary>
    public interface IProgressReportingStep : ICustomizationStep
    {
        Task ExecuteAsync(
            IGuestShell shell,
            GalleryItem item,
            VmCustomizations customizations,
            ILogger logger,
            IStepProgress progress,
            CancellationToken ct);
    }
}

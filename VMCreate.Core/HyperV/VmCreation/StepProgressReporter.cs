using System;

namespace VMCreate
{
    /// <summary>
    /// Forwards a step's <see cref="IStepProgress"/> reports to the deployment
    /// progress, labelled with the step's name so the GUI updates that step's
    /// card and the CLI prints it next to the name.
    /// </summary>
    internal sealed class StepProgressReporter : IStepProgress
    {
        private readonly IProgress<CreateVMProgressInfo> _progress;
        private readonly string _stepName;
        private readonly VmDeploymentPhase _phase;

        public StepProgressReporter(IProgress<CreateVMProgressInfo> progress, string stepName, VmDeploymentPhase phase)
        {
            _progress = progress ?? throw new ArgumentNullException(nameof(progress));
            _stepName = stepName;
            _phase = phase;
        }

        public void Report(string detail, int percent)
        {
            _progress.Report(new CreateVMProgressInfo
            {
                Phase = _phase,
                StepName = _stepName,
                StepDetail = detail,
                ProgressPercentage = Math.Clamp(percent, 0, 100),
            });
        }
    }
}

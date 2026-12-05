using System;
using System.Text.Json;

namespace VMCreate.CLI.Progress
{
    /// <summary>
    /// Emits one JSON line to stdout per progress event (NDJSON / JSON Lines).
    /// Designed for consumption by automated test harnesses and CI pipelines.
    ///
    /// Schema: {"phase":"Download","percentage":42,"speed_mbps":12.3,"uri":"https://..."}
    /// Customization steps add "step" (the step name) and, while a long step
    /// reports its own progress, "detail":
    /// {"phase":"PostBoot","percentage":35,"step":"Update System Packages","detail":"Installing 120 of 318 packages"}
    /// </summary>
    public class JsonProgressReporter : IProgress<CreateVMProgressInfo>
    {
        private static readonly JsonSerializerOptions _opts = new()
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        };

        public void Report(CreateVMProgressInfo? value)
        {
            if (value == null) return;

            var payload = new ProgressPayload
            {
                Phase = value.Phase.ToString(),
                Percentage = value.ProgressPercentage > 0 ? value.ProgressPercentage : null,
                SpeedMbps = value.DownloadSpeed > 0 ? Math.Round(value.DownloadSpeed, 2) : null,
                Uri = !string.IsNullOrEmpty(value.URI) ? value.URI : null,
                // DetectedGeneration is int? (1 = MBR/BIOS, 2 = UEFI/GPT, null = undetected);
                // the NDJSON schema keeps it a string.
                DetectedGeneration = value.DetectedGeneration?.ToString(),
                Step = !string.IsNullOrEmpty(value.StepName) ? value.StepName : null,
                Detail = !string.IsNullOrEmpty(value.StepDetail) ? value.StepDetail : null,
            };

            Console.WriteLine(JsonSerializer.Serialize(payload, _opts));
        }

        /// <summary>
        /// The final line of a successful run, naming the created VM (the
        /// requested name plus its <c>_yyyyMMddHHmmss</c> suffix):
        /// {"phase":"Done","vm_name":"kali_20261025162932"}
        /// </summary>
        public static string DoneLine(string vmName)
            => JsonSerializer.Serialize(new ProgressPayload { Phase = "Done", VmName = vmName }, _opts);

        private sealed class ProgressPayload
        {
            // Serialized DTO — nullable members are omitted from NDJSON output
            // via JsonIgnoreCondition.WhenWritingNull.
            public string Phase { get; set; } = "";
            public int? Percentage { get; set; }
            public double? SpeedMbps { get; set; }
            public string? Uri { get; set; }
            public string? DetectedGeneration { get; set; }
            public string? VmName { get; set; }
            public string? Step { get; set; }
            public string? Detail { get; set; }
        }
    }
}

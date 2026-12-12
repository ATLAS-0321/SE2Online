namespace Y51_SE2Online.Core;

/// <summary>Pulsar builds (compiled from source by Pulsar, which always defines PULSAR) send no crash reports, analytics or telemetry.</summary>
public static class PulsarBuild
{
	public static bool Is { get; } =
#if PULSAR
		true;
#else
		false;
#endif

	public static bool Telemetry(bool pulsar) => !pulsar;

	/// <summary>Once per install: the flag lives in the plugin's settings.</summary>
	public static bool ShowNotice(bool pulsar, bool shown) => pulsar && !shown;

	public const string NoticeTitle = "SE2 Online on Pulsar";

	public const string NoticeText = "Crash reporting, analytics and telemetry are not supported nor enabled on Pulsar, since Pulsar has restrictions that are out of our control, or are met with resistance. If you have an issue with the Pulsar version of SE2 Online, please contact the Pulsar Discord.";
}

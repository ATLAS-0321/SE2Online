# Crash report redirect checks

Requires .NET 9 and an installed Space Engineers 2 `Game2` directory. Exercises `CrashReportRedirect` against the real `VRage.Core` `CrashHandler`, `CollectedCrash`, `FormattedCrashReport`, `DiagnosticReporter`, and `GdprOptions` using a loopback HTTP receiver (no traffic is sent to Keen or to the production `analytics.se2.online` server).

```bash
DOTNET_ReadyToRun=0 dotnet run --project Tests/CrashReportRedirectChecks -c Release -- "/path/to/SpaceEngineers2/Game2" "Y51_SE2Online/bin/Release/Y51_SE2Online.dll"
```

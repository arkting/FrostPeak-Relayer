#if !RELAYER_CORE
using FrostPeak.Relayer.Desktop;
using FrostPeak.Relayer.Configuration;
using FrostPeak.Relayer.Localization;
#endif
using FrostPeak.Relayer.Runtime;

namespace FrostPeak.Relayer;

internal static class Program
{
#if !RELAYER_CORE
    [STAThread]
#endif
    private static int Main(string[] args)
    {
        if (CliCommandRunner.TryRun(args, out var exitCode))
            return exitCode;

        if (RelaunchCoordinator.IsRelaunchArguments(args, out var parentPid, out var readyEventName, out var ackEventName))
        {
            if (!RelaunchCoordinator.WaitAndRelaunchParent(parentPid, readyEventName, ackEventName))
            {
#if RELAYER_CORE
                Console.Error.WriteLine("Unable to start Relayer. Please run it manually.");
#else
                var language = RelayerApplicationContext.ResolveDesktopLanguage(
                    RelayerApplicationContext.ReadSavedDesktopLanguage());
                DesktopText.CurrentLanguage = language;
                ApplicationConfiguration.Initialize();
                DesktopDialogs.Notice(DesktopText.Get("startAfterRestartFailed", language),
                    DesktopText.Get("title", language), language, MessageBoxIcon.Error);
#endif
                return 1;
            }
            return 0;
        }

#if RELAYER_CORE
        if (CoreHostRunner.IsDaemonArguments(args, out var bootPipeName))
            return CoreHostRunner.RunDaemon(bootPipeName);

        return CoreHostRunner.LaunchDetachedDaemon();
#else
        using var instanceMutex = new Mutex(initiallyOwned: false, ControlIpc.InstanceMutexName);
        var ownsMutex = false;
        try
        {
            try
            {
                ownsMutex = instanceMutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                ownsMutex = true;
            }

            var language = RelayerApplicationContext.ResolveDesktopLanguage(
                RelayerApplicationContext.ReadSavedDesktopLanguage());
            DesktopText.CurrentLanguage = language;

            if (!ownsMutex)
            {
                ApplicationConfiguration.Initialize();
                DesktopDialogs.Notice(DesktopText.Get("alreadyRunning", language),
                    DesktopText.Get("title", language), language, MessageBoxIcon.Information,
                    DesktopText.Get("alreadyRunningAcknowledge", language));
                return 0;
            }

            ApplicationConfiguration.Initialize();
            try
            {
                Application.Run(new RelayerApplicationContext());
            }
            catch (ConfigurationRepairDeclinedException)
            {
            }
            return 0;
        }
        finally
        {
            if (ownsMutex) instanceMutex.ReleaseMutex();
        }
#endif
    }
}

using FrostPeak.Relayer.Desktop;
using FrostPeak.Relayer.Configuration;
using FrostPeak.Relayer.Localization;

namespace FrostPeak.Relayer;

internal static class Program
{
    private const string InstanceMutexName = @"Local\FrostPeak.Relayer.SingleInstance";

    [STAThread]
    private static void Main()
    {
        using var instanceMutex = new Mutex(initiallyOwned: false, InstanceMutexName);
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
                return;
            }

            ApplicationConfiguration.Initialize();
            try
            {
                Application.Run(new RelayerApplicationContext());
            }
            catch (ConfigurationRepairDeclinedException)
            {
            }
        }
        finally
        {
            if (ownsMutex) instanceMutex.ReleaseMutex();
        }
    }
}

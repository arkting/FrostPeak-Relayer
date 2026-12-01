using FrostPeak.Relayer.Configuration;
using FrostPeak.Relayer.Localization;
using FrostPeak.Relayer.Runtime;
using FrostPeak.Relayer.Web;
using Microsoft.Win32;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;

namespace FrostPeak.Relayer.Desktop
{
    internal sealed class RelayerApplicationContext : ApplicationContext
    {
        private const string AppPreferencesKeyPath = @"Software\FrostPeak\Relayer";
        private const string DesktopLanguageValueName = "DesktopLanguage";
        private const string HelpUrl = "https://support.frostpeak.studio/relayer/";

        private readonly Icon _applicationIcon = DesktopIconAssets.CreateDefaultIcon();
        private readonly Icon _errorIcon = DesktopIconAssets.CreateErrorIcon();
        private readonly NotifyIcon _trayIcon;
        private readonly RelayerWebHost _webHost = new();
        private readonly ControlIpc.Server _controlServer;
        private readonly AppSettings _activeSettings;
        private AppSettings _draftSettings;
        private readonly string _loadedConfigFingerprint;
        private string _desktopLanguage;
        private readonly Control _dispatcher = new();
        private readonly System.Windows.Forms.Timer _configChangeTimer = new() { Interval = 250 };
        private readonly FileSystemWatcher _configWatcher;
        private readonly ToolStripMenuItem _pendingItem;
        private readonly ToolStripMenuItem _settingsItem;
        private readonly ToolStripMenuItem _languageItem;
        private readonly Dictionary<string, ToolStripMenuItem> _languageItems = new(StringComparer.OrdinalIgnoreCase);
        private readonly ToolStripMenuItem _helpItem;
        private readonly ToolStripMenuItem _aboutItem;
        private readonly ToolStripMenuItem _restartItem;
        private readonly ToolStripMenuItem _exitItem;
        private SettingsForm? _settingsWindow;
        private Form? _aboutWindow;
        private string? _lastError;
        private bool _restartPending;
        private bool _isRestarting;
        private bool _isExiting;

        public RelayerApplicationContext()
        {
            _desktopLanguage = ResolveDesktopLanguage(ReadSavedDesktopLanguage());
            DesktopText.CurrentLanguage = _desktopLanguage;
            var loadedConfig = AppSettings.LoadOrCreate(
                () => DesktopDialogs.Confirm(DesktopText.Get("configErrorBody", _desktopLanguage),
                    DesktopText.Get("configErrorTitle", _desktopLanguage), _desktopLanguage,
                    DesktopText.Get("repairYes", _desktopLanguage), DesktopText.Get("repairNo", _desktopLanguage),
                    fitContentWidth: true));
            _activeSettings = CopySettings(loadedConfig.Settings);
            _draftSettings = CopySettings(_activeSettings);
            _loadedConfigFingerprint = loadedConfig.Fingerprint;
            _pendingItem = new ToolStripMenuItem(DesktopText.Get("pendingChanges")) { Enabled = false, Visible = false };
            _settingsItem = new ToolStripMenuItem(DesktopText.Get("settings"), null, (_, _) => ShowSettings());
            _languageItem = new ToolStripMenuItem(DesktopText.Get("language"));
            foreach (var language in DesktopText.SupportedLanguages)
            {
                var item = new ToolStripMenuItem(DesktopText.GetLanguageName(language))
                {
                    Checked = string.Equals(_desktopLanguage, language, StringComparison.OrdinalIgnoreCase),
                    CheckOnClick = true
                };
                item.Click += (_, _) => SaveDesktopLanguage(language);
                _languageItems.Add(language, item);
                _languageItem.DropDownItems.Add(item);
            }
            _helpItem = new ToolStripMenuItem(DesktopText.Get("help"), null, (_, _) => OpenHelp());
            _aboutItem = new ToolStripMenuItem(DesktopText.Get("about"), null, (_, _) => ShowAbout());
            _restartItem = new ToolStripMenuItem(DesktopText.Get("restart"), null, async (_, _) => await RestartServiceAsync());
            _exitItem = new ToolStripMenuItem(DesktopText.Get("exit"), null, async (_, _) => await ExitAsync());

            var menu = new ContextMenuStrip();
            menu.Items.AddRange([_pendingItem, _settingsItem, _languageItem, _helpItem, _aboutItem, _restartItem, _exitItem]);
            _trayIcon = new NotifyIcon
            {
                Icon = _applicationIcon,
                Text = DesktopText.Get("title"),
                ContextMenuStrip = menu,
                Visible = true
            };

            _ = _dispatcher.Handle;
            _configChangeTimer.Tick += (_, _) =>
            {
                _configChangeTimer.Stop();
                UpdatePendingState();
            };
            _configWatcher = new FileSystemWatcher(Path.GetDirectoryName(AppSettings.FilePath)!, Path.GetFileName(AppSettings.FilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
            };
            _configWatcher.Changed += QueueConfigChange;
            _configWatcher.Created += QueueConfigChange;
            _configWatcher.Deleted += QueueConfigChange;
            _configWatcher.Renamed += (_, _) => QueueConfigChange();
            _configWatcher.EnableRaisingEvents = true;
            UpdatePendingState();

            CheckStorageWritable();
            SyncAutoStartPathOnStartup();
            _controlServer = new ControlIpc.Server(HandleControlCommandAsync);
            _ = StartServiceAsync();
        }

        private void CheckStorageWritable()
        {
            if (!AppSettings.TryEnsureStorageAccessible(_activeSettings.StoragePath, out var error))
            {
                SetError($"Storage directory is not writable: {error}");
            }
        }

        private async Task StartServiceAsync()
        {
            try
            {
                await _webHost.StartAsync(_activeSettings);
                if (_lastError?.StartsWith("Web service:", StringComparison.Ordinal) == true)
                    ClearError();
            }
            catch (Exception ex)
            {
                SetError($"Web service: {ex.Message}");
            }
        }

        private async Task RestartServiceAsync()
        {
            if (_isExiting || _isRestarting) return;
            if (!DesktopDialogs.Confirm(DesktopText.Get("confirmServiceInterruption", _desktopLanguage),
                    DesktopText.Get("restart", _desktopLanguage), _desktopLanguage))
                return;
            if (_isExiting || _isRestarting) return;

            _isRestarting = true;
            try
            {
                var executable = AutoStartManager.GetCurrentExecutablePath()
                    ?? Environment.ProcessPath ?? Application.ExecutablePath;
                if (!await RelaunchCoordinator.TryStartRelaunchHelperAsync(executable))
                {
                    DesktopDialogs.Notice(DesktopText.Get("restartFailed", _desktopLanguage),
                        DesktopText.Get("title", _desktopLanguage), _desktopLanguage, MessageBoxIcon.Error);
                    return;
                }

                await ShutdownAndExitAsync();
            }
            finally
            {
                _isRestarting = false;
            }
        }

        private Task<bool> HandleControlCommandAsync(string command)
        {
            if (_dispatcher.IsDisposed || !_dispatcher.IsHandleCreated)
                return Task.FromResult(false);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                _dispatcher.BeginInvoke(new Action(async () =>
                {
                    try
                    {
                        if (string.Equals(command, "EXIT", StringComparison.Ordinal))
                        {
                            if (_isExiting || _isRestarting)
                            {
                                tcs.TrySetResult(false);
                                return;
                            }
                            tcs.TrySetResult(true);
                            await ShutdownAndExitAsync();
                            return;
                        }

                        if (string.Equals(command, "RESTART", StringComparison.Ordinal))
                        {
                            if (_isExiting || _isRestarting)
                            {
                                tcs.TrySetResult(false);
                                return;
                            }
                            _isRestarting = true;
                            try
                            {
                                var executable = AutoStartManager.GetCurrentExecutablePath()
                                    ?? Environment.ProcessPath ?? Application.ExecutablePath;
                                if (!await RelaunchCoordinator.TryStartRelaunchHelperAsync(executable))
                                {
                                    _isRestarting = false;
                                    tcs.TrySetResult(false);
                                    return;
                                }
                                tcs.TrySetResult(true);
                                await ShutdownAndExitAsync();
                                return;
                            }
                            catch
                            {
                                _isRestarting = false;
                                tcs.TrySetResult(false);
                                return;
                            }
                        }

                        tcs.TrySetResult(false);
                    }
                    catch
                    {
                        tcs.TrySetResult(false);
                    }
                }));
            }
            catch
            {
                tcs.TrySetResult(false);
            }
            return tcs.Task;
        }

        private void ShowSettings()
        {
            if (_settingsWindow is { IsDisposed: false } existing)
            {
                FocusWindow(existing);
                return;
            }

            var form = new SettingsForm(_draftSettings, IsAutoStartEnabled(), SaveSettings);
            _settingsWindow = form;
            form.FormClosed += (_, _) =>
            {
                if (ReferenceEquals(_settingsWindow, form))
                    _settingsWindow = null;
            };
            form.Show();
            FocusWindow(form);
        }

        private static void FocusWindow(Form form)
        {
            if (form.IsDisposed) return;
            if (form.WindowState == FormWindowState.Minimized)
                form.WindowState = FormWindowState.Normal;
            if (!form.Visible)
                form.Show();
            form.BringToFront();
            form.Activate();
        }

        private bool SaveSettings(AppSettings updated, bool autoStartChanged, bool startWithWindows, bool configChanged)
        {
            try
            {
                if (configChanged)
                {
                    updated.Save();
                    _draftSettings = CopySettings(updated);
                    UpdatePendingState();
                }
                if (autoStartChanged)
                    AutoStartManager.Apply(startWithWindows);
                return true;
            }
            catch (Exception ex)
            {
                SetError($"Settings: {ex.Message}");
                return false;
            }
        }

        private void SaveDesktopLanguage(string language)
        {
            if (!DesktopText.SupportedLanguages.Contains(language, StringComparer.OrdinalIgnoreCase)) return;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(AppPreferencesKeyPath, writable: true)
                    ?? Registry.CurrentUser.CreateSubKey(AppPreferencesKeyPath, writable: true);
                key.SetValue(DesktopLanguageValueName, language, RegistryValueKind.String);
                _desktopLanguage = language;
                DesktopText.CurrentLanguage = language;
                RefreshMenuText();
            }
            catch (Exception ex)
            {
                SetError($"Settings: {ex.Message}");
            }
        }

        internal static string? ReadSavedDesktopLanguage()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(AppPreferencesKeyPath, writable: false);
                return key?.GetValue(DesktopLanguageValueName) as string;
            }
            catch
            {
                return null;
            }
        }

        internal static string ResolveDesktopLanguage(string? savedLanguage)
        {
            var saved = DesktopText.SupportedLanguages.FirstOrDefault(value =>
                string.Equals(savedLanguage, value, StringComparison.OrdinalIgnoreCase));
            if (saved is not null) return saved;
            if (!string.IsNullOrWhiteSpace(savedLanguage)) return "en";

            var systemLanguage = CultureInfo.CurrentUICulture.Name;
            if (systemLanguage.StartsWith("ru", StringComparison.OrdinalIgnoreCase)) return "ru";
            if (systemLanguage.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase)
                || systemLanguage.StartsWith("zh-TW", StringComparison.OrdinalIgnoreCase)
                || systemLanguage.StartsWith("zh-HK", StringComparison.OrdinalIgnoreCase)
                || systemLanguage.StartsWith("zh-MO", StringComparison.OrdinalIgnoreCase)) return "zh-TW";
            if (systemLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return "zh-CN";
            if (systemLanguage.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return "en";
            return "en";
        }

        private void UpdatePendingState()
        {
            try
            {
                _restartPending = !string.Equals(AppSettings.GetFileFingerprint(), _loadedConfigFingerprint, StringComparison.Ordinal);
            }
            catch
            {
                _restartPending = true;
            }
            _pendingItem.Text = DesktopText.Get("pendingChanges", _desktopLanguage);
            _pendingItem.Visible = _restartPending;
            RefreshMenuText();
        }

        private void QueueConfigChange()
        {
            try
            {
                if (_dispatcher.IsDisposed || !_dispatcher.IsHandleCreated) return;
                _dispatcher.BeginInvoke(new Action(() =>
                {
                    _configChangeTimer.Stop();
                    _configChangeTimer.Start();
                }));
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void QueueConfigChange(object? sender, FileSystemEventArgs e) => QueueConfigChange();

        private static AppSettings CopySettings(AppSettings source) => new()
        {
            WebDisplayName = source.WebDisplayName,
            CustomDownloadAddress = source.CustomDownloadAddress,
            ClientIconData = source.ClientIconData,
            ClientIconMimeType = source.ClientIconMimeType,
            ListenIp = source.ListenIp,
            StoragePath = source.StoragePath,
            UseDeduplication = source.UseDeduplication,
            Port = source.Port is >= 1 and <= 65535 ? source.Port : null,
            MaxFileSizeMb = source.MaxFileSizeMb,
            MaxLifetimeHours = source.MaxLifetimeHours,
            MaxUploadSpeedMbps = source.MaxUploadSpeedMbps,
            EnableChunkedUpload = source.EnableChunkedUpload,
            MaxConcurrentUploads = source.MaxConcurrentUploads,
            MaxDownloadSpeedMbps = source.MaxDownloadSpeedMbps,
            MaxConcurrentDownloads = source.MaxConcurrentDownloads,
            AllowVisitorCustomDownloadCount = source.AllowVisitorCustomDownloadCount,
            IpRestrictionMode = source.IpRestrictionMode,
            IpRestrictionEntries = source.IpRestrictionEntries,
            EnableCustomCss = source.EnableCustomCss,
            CustomCss = source.CustomCss,
            EnableCustomScript = source.EnableCustomScript,
            CustomScript = source.CustomScript,
            AllowVisitorCustomLifetime = source.AllowVisitorCustomLifetime,
            PresetLifetimeHours = CopyPresetSlots(source.PresetLifetimeHours),
        };

        private static int?[] CopyPresetSlots(int?[]? values)
        {
            var result = new int?[5];
            if (values is not null) Array.Copy(values, result, Math.Min(values.Length, result.Length));
            return result;
        }

        private void SyncAutoStartPathOnStartup()
        {
            try
            {
                AutoStartManager.SyncPathOnStartup();
            }
            catch (Exception ex)
            {
                SetError($"Settings: {ex.Message}");
            }
        }

        private bool IsAutoStartEnabled()
        {
            try
            {
                return AutoStartManager.IsEnabled();
            }
            catch (Exception ex)
            {
                SetError($"Settings: {ex.Message}");
                return false;
            }
        }

        private void RefreshMenuText()
        {
            var language = _desktopLanguage;
            _pendingItem.Text = DesktopText.Get("pendingChanges", language);
            foreach (var (code, item) in _languageItems)
                item.Checked = string.Equals(language, code, StringComparison.OrdinalIgnoreCase);
            _settingsItem.Text = DesktopText.Get("settings", language);
            _languageItem.Text = DesktopText.Get("language", language);
            _helpItem.Text = DesktopText.Get("help", language);
            _aboutItem.Text = DesktopText.Get("about", language);
            _restartItem.Text = DesktopText.Get("restart", language);
            _exitItem.Text = DesktopText.Get("exit", language);
            if (_lastError is null) _trayIcon.Text = DesktopText.Get("title", language);
        }

        private void OpenHelp()
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(HelpUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                DesktopDialogs.Notice(ex.Message, DesktopText.Get("title"), _desktopLanguage, MessageBoxIcon.Error);
            }
        }

        private void ShowAbout()
        {
            if (_aboutWindow is { IsDisposed: false } existing)
            {
                FocusWindow(existing);
                return;
            }

            var logo = DesktopIconAssets.CreateAboutLogo();
            var aboutIcon = DesktopIconAssets.CreateDefaultIcon();
            var form = new Form
            {
                Text = DesktopText.Get("aboutTitle"),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen,
                MinimizeBox = false,
                MaximizeBox = false,
                ClientSize = new Size(560, 340),
                Icon = aboutIcon
            };
            var logoBox = new PictureBox
            {
                Image = logo,
                SizeMode = PictureBoxSizeMode.Zoom,
                Size = new Size(128, 128)
            };
            var productFont = new Font(form.Font.FontFamily, 16, FontStyle.Bold);
            var copyrightFont = new Font(form.Font.FontFamily, 12, FontStyle.Regular);
            var detailsFont = new Font(form.Font.FontFamily, 10, FontStyle.Regular);
            var productLabel = new Label
            {
                Text = AppMetadata.ProductName,
                Font = productFont,
                AutoSize = true,
                TextAlign = ContentAlignment.MiddleLeft
            };
            var copyrightLabel = new Label
            {
                Text = AppMetadata.Copyright,
                Font = copyrightFont,
                AutoSize = true,
                TextAlign = ContentAlignment.MiddleLeft
            };
            var runtimeLabel = new Label
            {
                Text = AppMetadata.RuntimeSummary,
                Font = detailsFont,
                AutoSize = true,
                TextAlign = ContentAlignment.MiddleLeft
            };
            var releaseLabel = new Label
            {
                Text = AppMetadata.ReleaseSummary,
                Font = detailsFont,
                AutoSize = true,
                TextAlign = ContentAlignment.MiddleLeft
            };

            const int leftMargin = 24;
            const int logoTitleGap = 18;
            const int labelGap = 12;
            const int productDetailsGap = 88;
            const int detailsLineGap = 16;
            const int detailsCopyrightGap = 88;
            const int originalClientHeight = 340;
            const int rightMargin = 100;
            var widestLineWidth = new[] { productLabel, runtimeLabel, releaseLabel, copyrightLabel }
                .Max(label => TextRenderer.MeasureText(label.Text, label.Font).Width);
            var originalContentHeight = logoBox.Height + logoTitleGap + productLabel.Height + labelGap + copyrightLabel.Height;
            var top = (originalClientHeight - originalContentHeight) / 2;
            logoBox.Location = new Point(leftMargin + 8, top - 51);
            var productTop = top + logoBox.Height + logoTitleGap;
            productLabel.Location = new Point(leftMargin, productTop - 72);
            runtimeLabel.Location = new Point(leftMargin, productLabel.Bottom + productDetailsGap);
            releaseLabel.Location = new Point(leftMargin, runtimeLabel.Bottom + detailsLineGap);
            copyrightLabel.Location = new Point(leftMargin, releaseLabel.Bottom + detailsCopyrightGap);
            form.ClientSize = new Size(leftMargin + widestLineWidth + rightMargin, copyrightLabel.Bottom + 52);
            form.Controls.Add(logoBox);
            form.Controls.Add(productLabel);
            form.Controls.Add(runtimeLabel);
            form.Controls.Add(releaseLabel);
            form.Controls.Add(copyrightLabel);
            _aboutWindow = form;
            form.FormClosed += (_, _) =>
            {
                if (ReferenceEquals(_aboutWindow, form))
                    _aboutWindow = null;
            };
            form.Disposed += (_, _) =>
            {
                logo.Dispose();
                aboutIcon.Dispose();
                productFont.Dispose();
                copyrightFont.Dispose();
                detailsFont.Dispose();
            };
            form.Show();
            FocusWindow(form);
        }

        private void SetError(string details)
        {
            _lastError = details;
            _trayIcon.Icon = _errorIcon;
            _trayIcon.Text = details.Length > 63 ? details[..63] : details;
            _trayIcon.BalloonTipTitle = "FrostPeak Relayer";
            _trayIcon.BalloonTipText = details.Length > 200 ? details[..200] : details;
            _trayIcon.BalloonTipIcon = ToolTipIcon.Error;
            _trayIcon.ShowBalloonTip(5000);
        }

        private void ClearError()
        {
            _lastError = null;
            _trayIcon.Icon = _applicationIcon;
            _trayIcon.Text = DesktopText.Get("title", _desktopLanguage);
        }

        private async Task ExitAsync()
        {
            if (_isExiting || _isRestarting) return;
            if (!DesktopDialogs.Confirm(DesktopText.Get("confirmServiceInterruption", _desktopLanguage),
                    DesktopText.Get("exit", _desktopLanguage), _desktopLanguage))
                return;
            if (_isExiting || _isRestarting) return;

            await ShutdownAndExitAsync();
        }

        private async Task ShutdownAndExitAsync()
        {
            if (_isExiting) return;
            _isExiting = true;
            await _webHost.StopAsync();
            _controlServer.Dispose();
            _configWatcher.Dispose();
            _configChangeTimer.Dispose();
            _dispatcher.Dispose();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            ExitThread();
        }

        protected override void ExitThreadCore()
        {
            _controlServer.Dispose();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _applicationIcon.Dispose();
            _errorIcon.Dispose();
            base.ExitThreadCore();
        }
    }

    internal static class DesktopDialogs
    {
        public static bool Confirm(string message, string title, string language,
            string? yesText = null, string? noText = null, bool fitContentWidth = false)
        {
            var resolvedYesText = yesText ?? DesktopText.Get("yes", language);
            var resolvedNoText = noText ?? DesktopText.Get("no", language);
            var dialogWidth = 480;
            var labelHeight = 55;
            var buttonTop = 94;
            var dialogHeight = 155;
            if (fitContentWidth)
            {
                const int sideMargin = 18;
                const int buttonGap = 12;
                const int buttonTextPadding = 48;
                var widestButtonText = Math.Max(
                    TextRenderer.MeasureText(resolvedYesText, SystemFonts.MessageBoxFont).Width,
                    TextRenderer.MeasureText(resolvedNoText, SystemFonts.MessageBoxFont).Width);
                var messageWidth = TextRenderer.MeasureText(message, SystemFonts.MessageBoxFont).Width;
                var titleWidth = TextRenderer.MeasureText(title, SystemFonts.MessageBoxFont).Width + 64;
                var buttonRowWidth = (widestButtonText + buttonTextPadding) * 2 + buttonGap;
                var desiredWidth = Math.Max(messageWidth, Math.Max(titleWidth, buttonRowWidth)) + sideMargin * 2;
                var workArea = Screen.FromPoint(Cursor.Position).WorkingArea;
                var maxWidth = Math.Max(320, workArea.Width - 40);
                dialogWidth = Math.Clamp(desiredWidth, 320, maxWidth);
                var textWidth = dialogWidth - sideMargin * 2;
                var measuredText = TextRenderer.MeasureText(message, SystemFonts.MessageBoxFont,
                    new Size(textWidth, 2000), TextFormatFlags.WordBreak);
                labelHeight = Math.Max(labelHeight, measuredText.Height + 8);
                buttonTop = sideMargin + labelHeight + 16;
                dialogHeight = buttonTop + 38 + 20;
            }
            using var dialog = new Form
            {
                Text = title,
                ClientSize = new Size(dialogWidth, dialogHeight),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen,
                MaximizeBox = false,
                MinimizeBox = false,
                ShowInTaskbar = false
            };
            var label = new Label
            {
                Text = message,
                Location = new Point(18, 18),
                Size = new Size(dialogWidth - 36, labelHeight),
                TextAlign = ContentAlignment.MiddleLeft
            };
            const int gap = 12;
            var buttonWidth = (dialog.ClientSize.Width - 36 - gap) / 2;
            var yes = new Button
            {
                Text = resolvedYesText,
                DialogResult = DialogResult.Yes,
                Location = new Point(18, buttonTop),
                Size = new Size(buttonWidth, 38)
            };
            var no = new Button
            {
                Text = resolvedNoText,
                DialogResult = DialogResult.No,
                Location = new Point(18 + buttonWidth + gap, buttonTop),
                Size = new Size(buttonWidth, 38)
            };
            dialog.Controls.AddRange([label, yes, no]);
            dialog.AcceptButton = no;
            dialog.CancelButton = no;
            dialog.Shown += (_, _) => no.Focus();
            return dialog.ShowDialog() == DialogResult.Yes;
        }

        public static void Notice(string message, string title, string language, MessageBoxIcon icon,
            string? okText = null)
        {
            using var dialog = new Form
            {
                Text = title,
                ClientSize = new Size(480, 150),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen,
                MaximizeBox = false,
                MinimizeBox = false,
                ShowInTaskbar = false
            };
            var label = new Label
            {
                Text = message,
                Location = new Point(18, 16),
                Size = new Size(444, 70),
                TextAlign = ContentAlignment.MiddleLeft
            };
            var ok = new Button
            {
                Text = okText ?? DesktopText.Get("ok", language),
                DialogResult = DialogResult.OK,
                Location = new Point(18, 98),
                Size = new Size(444, 36)
            };
            dialog.Controls.AddRange([label, ok]);
            dialog.AcceptButton = ok;
            dialog.ShowDialog();
        }
    }

    internal sealed class SettingsForm : Form
    {
        private readonly AppSettings _settings;
        private readonly Func<AppSettings, bool, bool, bool, bool> _save;
        private readonly bool _originalAutoStart;
        private readonly CheckBox _autoStart;
        private readonly TextBox _storagePath;
        private readonly TextBox _webDisplayName;
        private readonly TextBox _customDownloadAddress;
        private readonly Button _browseClientIconButton;
        private readonly Button _restoreDefaultClientIconButton;
        private readonly TextBox _listenIp;
        private readonly TextBox _port;
        private readonly CheckBox _useDeduplication;
        private readonly TextBox _maxFileSizeMb;
        private readonly TextBox _maxLifetimeHours;
        private readonly CheckBox _allowVisitorCustomLifetime;
        private readonly CheckBox _allowVisitorCustomDownloadCount;
        private readonly ComboBox _ipRestrictionMode;
        private readonly TextBox _ipRestrictionEntries;
        private readonly CheckBox _enableCustomCss;
        private readonly TextBox _customCss;
        private readonly CheckBox _enableCustomScript;
        private readonly TextBox _customScript;
        private readonly TextBox[] _presetLifetimeBoxes;
        private readonly TextBox _maxDownloadSpeedMbps;
        private readonly TextBox _maxUploadSpeedMbps;
        private readonly CheckBox _enableChunkedUpload;
        private readonly TextBox _maxConcurrentUploads;
        private readonly TextBox _maxConcurrentDownloads;
        private readonly Button _saveButton;
        private readonly ToolTip _deduplicationToolTip = new();
        private readonly ToolTip _clientIconToolTip = new();
        private readonly AppSettings _originalSettings;
        private string? _lastCheckedPath;
        private bool? _lastStorageCheckPassed;
        private string? _lastStorageCheckError;
        private int _storageCheckVersion;
        private Task<(bool Passed, string Error)>? _storageCheckTask;
        private string? _storageCheckTaskPath;
        private bool _allowClose;

        public SettingsForm(AppSettings settings, bool startWithWindows, Func<AppSettings, bool, bool, bool, bool> save)
        {
            _originalAutoStart = startWithWindows;
            _originalSettings = new AppSettings
            {
                WebDisplayName = settings.WebDisplayName,
                CustomDownloadAddress = settings.CustomDownloadAddress,
                ClientIconData = settings.ClientIconData,
                ClientIconMimeType = settings.ClientIconMimeType,
                ListenIp = settings.ListenIp,
                StoragePath = settings.StoragePath,
                UseDeduplication = settings.UseDeduplication,
                Port = settings.Port is >= 1 and <= 65535 ? settings.Port : null,
                MaxFileSizeMb = settings.MaxFileSizeMb,
                MaxLifetimeHours = settings.MaxLifetimeHours,
                MaxUploadSpeedMbps = settings.MaxUploadSpeedMbps,
                EnableChunkedUpload = settings.EnableChunkedUpload,
                MaxConcurrentUploads = settings.MaxConcurrentUploads,
                MaxDownloadSpeedMbps = settings.MaxDownloadSpeedMbps,
                MaxConcurrentDownloads = settings.MaxConcurrentDownloads,
                AllowVisitorCustomLifetime = settings.AllowVisitorCustomLifetime,
                AllowVisitorCustomDownloadCount = settings.AllowVisitorCustomDownloadCount,
                IpRestrictionMode = settings.IpRestrictionMode,
                IpRestrictionEntries = settings.IpRestrictionEntries,
                EnableCustomCss = settings.EnableCustomCss,
                CustomCss = settings.CustomCss,
                EnableCustomScript = settings.EnableCustomScript,
                CustomScript = settings.CustomScript,
                PresetLifetimeHours = CopyPresetSlots(settings.PresetLifetimeHours),
            };
            _settings = new AppSettings
            {
                WebDisplayName = _originalSettings.WebDisplayName,
                CustomDownloadAddress = _originalSettings.CustomDownloadAddress,
                ClientIconData = _originalSettings.ClientIconData,
                ClientIconMimeType = _originalSettings.ClientIconMimeType,
                ListenIp = _originalSettings.ListenIp,
                StoragePath = _originalSettings.StoragePath,
                UseDeduplication = _originalSettings.UseDeduplication,
                Port = _originalSettings.Port,
                MaxFileSizeMb = _originalSettings.MaxFileSizeMb,
                MaxLifetimeHours = _originalSettings.MaxLifetimeHours,
                MaxUploadSpeedMbps = _originalSettings.MaxUploadSpeedMbps,
                EnableChunkedUpload = _originalSettings.EnableChunkedUpload,
                MaxConcurrentUploads = _originalSettings.MaxConcurrentUploads,
                MaxDownloadSpeedMbps = _originalSettings.MaxDownloadSpeedMbps,
                MaxConcurrentDownloads = _originalSettings.MaxConcurrentDownloads,
                AllowVisitorCustomLifetime = _originalSettings.AllowVisitorCustomLifetime,
                AllowVisitorCustomDownloadCount = _originalSettings.AllowVisitorCustomDownloadCount,
                IpRestrictionMode = _originalSettings.IpRestrictionMode,
                IpRestrictionEntries = _originalSettings.IpRestrictionEntries,
                EnableCustomCss = _originalSettings.EnableCustomCss,
                CustomCss = _originalSettings.CustomCss,
                EnableCustomScript = _originalSettings.EnableCustomScript,
                CustomScript = _originalSettings.CustomScript,
                PresetLifetimeHours = CopyPresetSlots(_originalSettings.PresetLifetimeHours),
            };
            _save = save;
            Text = DesktopText.Get("settings");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MinimizeBox = false;
            MaximizeBox = false;
            var settingsIcon = DesktopIconAssets.CreateDefaultIcon();
            Icon = settingsIcon;

            const int sideMargin = 18;
            const int labelInputGap = 20;
            const int longInputWidth = 480;
            const int longInputHeight = 28;
            var ipEntriesHeight = Math.Max(120, Font.Height * 5 + 20);
            var customCssCheckTop = 795 + ipEntriesHeight + 18;
            var customCssTop = customCssCheckTop + 28;
            var customScriptCheckTop = customCssTop + ipEntriesHeight + 18;
            var customScriptTop = customScriptCheckTop + 28;
            var saveTop = customScriptTop + ipEntriesHeight + 18;
            saveTop += 40;
            var rowLabels = new[]
            {
                "autoStart", "webDisplayName", "clientIcon", "customDownloadAddress", "listenIp", "port", "storagePath", "useDeduplication", "maxFileSize",
                "maxLifetime", "allowCustomLifetime", "presetLifetimes", "allowCustomDownloadCount", "maxUploadSpeed", "enableChunkedUpload", "maxConcurrentUploads", "maxDownloadSpeed", "maxConcurrentDownloads", "ipRestriction", "customCss", "customScript"
            }.Select(key => DesktopText.Get(key)).ToArray();
            var widestLabel = rowLabels.Max(label => TextRenderer.MeasureText(label, Font).Width);
            widestLabel = Math.Max(widestLabel,
                TextRenderer.MeasureText(DesktopText.Get("customDownloadAddress") + " ?", Font).Width);
            var longInputX = sideMargin + widestLabel + labelInputGap;
            ClientSize = new Size(longInputX + longInputWidth + sideMargin, saveTop + 38 + 20);

            _autoStart = new CheckBox
            {
                Text = DesktopText.Get("autoStart"), AutoSize = true,
                Checked = startWithWindows, Location = new Point(18, 23)
            };
            Controls.Add(_autoStart);

            Controls.Add(new Label { Text = DesktopText.Get("webDisplayName"), AutoSize = true, Location = new Point(18, 63) });
            _webDisplayName = new TextBox
            {
                Text = _settings.WebDisplayName,
                PlaceholderText = "<b>FrostPeak</b> Relayer",
                MaxLength = 256,
                Location = new Point(longInputX, 58),
                Size = new Size(longInputWidth, longInputHeight)
            };
            Controls.Add(_webDisplayName);

            Controls.Add(new Label { Text = DesktopText.Get("clientIcon"), AutoSize = true, Location = new Point(18, 103) });
            const int iconButtonGap = 12;
            var iconButtonWidth = (longInputWidth - iconButtonGap) / 2;
            _browseClientIconButton = new Button
            {
                Text = DesktopText.Get("browseClientIcon"),
                Location = new Point(longInputX, 98),
                Size = new Size(iconButtonWidth, 36)
            };
            _browseClientIconButton.Click += (_, _) => BrowseClientIcon();
            Controls.Add(_browseClientIconButton);
            _restoreDefaultClientIconButton = new Button
            {
                Text = DesktopText.Get("restoreDefaultClientIcon"),
                Location = new Point(longInputX + iconButtonWidth + iconButtonGap, 98),
                Size = new Size(iconButtonWidth, 36)
            };
            _restoreDefaultClientIconButton.Click += (_, _) => ConfirmRestoreDefaultClientIcon();
            Controls.Add(_restoreDefaultClientIconButton);
            UpdateClientIconButtons();

            var helpFont = new Font(Font, FontStyle.Bold | FontStyle.Underline);
            var customDownloadAddressLabel = new Label
            {
                Text = DesktopText.Get("customDownloadAddress"), AutoSize = true, Location = new Point(18, 143)
            };
            Controls.Add(customDownloadAddressLabel);
            var customDownloadAddressHelp = new Label
            {
                Text = "?", AutoSize = true, Font = helpFont,
                Cursor = Cursors.Help, ForeColor = SystemColors.HotTrack,
                Location = new Point(18 + TextRenderer.MeasureText(customDownloadAddressLabel.Text, Font).Width + 4, 143)
            };
            _deduplicationToolTip.SetToolTip(customDownloadAddressHelp, DesktopText.Get("customDownloadAddressHelp"));
            Controls.Add(customDownloadAddressHelp);
            _customDownloadAddress = new TextBox
            {
                Text = _settings.CustomDownloadAddress,
                PlaceholderText = DesktopText.Get("customDownloadAddressHint"),
                Location = new Point(longInputX, 138),
                Size = new Size(longInputWidth, longInputHeight)
            };
            Controls.Add(_customDownloadAddress);

            Controls.Add(new Label { Text = DesktopText.Get("listenIp"), AutoSize = true, Location = new Point(18, 143) });
            _listenIp = new TextBox
            {
                Text = _settings.ListenIp,
                PlaceholderText = "0.0.0.0",
                Location = new Point(longInputX, 138),
                Size = new Size(longInputWidth, longInputHeight)
            };
            Controls.Add(_listenIp);

            Controls.Add(new Label { Text = DesktopText.Get("port"), AutoSize = true, Location = new Point(18, 183) });
            _port = new TextBox
            {
                Text = _settings.Port?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                PlaceholderText = DesktopText.Get("portHint"), MaxLength = 10,
                Location = new Point(longInputX, 178), Size = new Size(longInputWidth, longInputHeight)
            };
            AttachDigitsOnly(_port, 65535, 1);
            Controls.Add(_port);

            Controls.Add(new Label { Text = DesktopText.Get("storagePath"), AutoSize = true, Location = new Point(18, 223) });
            _storagePath = new TextBox
            {
                Text = string.Equals(_settings.StoragePath, "/", StringComparison.Ordinal) ? string.Empty : _settings.StoragePath,
                PlaceholderText = "/",
                Location = new Point(longInputX, 218),
                Size = new Size(longInputWidth, longInputHeight),
                ReadOnly = true,
                TabStop = false
            };
            Controls.Add(_storagePath);

            const int rowMargin = 18;
            const int rowGap = 12;
            var browseButton = new Button
            {
                Text = DesktopText.Get("browse"),
                Bounds = GetButtonRowBounds(0, 2, ClientSize.Width, rowMargin, rowGap, 36, 256)
            };
            browseButton.Click += (_, _) => BrowseStoragePath();
            Controls.Add(browseButton);

            var resetStoragePathButton = new Button
            {
                Text = DesktopText.Get("resetStoragePath"),
                Bounds = GetButtonRowBounds(1, 2, ClientSize.Width, rowMargin, rowGap, 36, 256)
            };
            resetStoragePathButton.Click += (_, _) => ConfirmResetStoragePath();
            Controls.Add(resetStoragePathButton);

            _useDeduplication = new CheckBox
            {
                Text = DesktopText.Get("useDeduplication"), AutoSize = true,
                Checked = _settings.UseDeduplication, Location = new Point(18, 300)
            };
            Controls.Add(_useDeduplication);
            var deduplicationHelp = new Label
            {
                Text = "?", AutoSize = true, Font = helpFont,
                Cursor = Cursors.Help, ForeColor = SystemColors.HotTrack,
                Location = new Point(_useDeduplication.Right + 8, _useDeduplication.Top + 1)
            };
            _deduplicationToolTip.SetToolTip(deduplicationHelp, DesktopText.Get("deduplicationHelp"));
            Controls.Add(deduplicationHelp);

            Controls.Add(new Label { Text = DesktopText.Get("maxFileSize"), AutoSize = true, Location = new Point(18, 352) });
            _maxFileSizeMb = new TextBox
            {
                Text = _settings.MaxFileSizeMb?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                PlaceholderText = DesktopText.Get("maxFileSizeHint"),
                MaxLength = 7, Location = new Point(longInputX, 347), Size = new Size(longInputWidth, longInputHeight)
            };
            AttachDigitsOnly(_maxFileSizeMb);
            Controls.Add(_maxFileSizeMb);

            Controls.Add(new Label { Text = DesktopText.Get("maxLifetime"), AutoSize = true, Location = new Point(18, 392) });
            _maxLifetimeHours = new TextBox
            {
                Text = _settings.MaxLifetimeHours?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                PlaceholderText = DesktopText.Get("maxLifetimeHint"),
                MaxLength = 5, Location = new Point(longInputX, 387), Size = new Size(longInputWidth, longInputHeight)
            };
            AttachDigitsOnly(_maxLifetimeHours);
            _maxLifetimeHours.Leave += (_, _) => NormalizePresetLifetimeFields();
            Controls.Add(_maxLifetimeHours);

            _allowVisitorCustomLifetime = new CheckBox
            {
                Text = DesktopText.Get("allowCustomLifetime"), AutoSize = true,
                Checked = _settings.AllowVisitorCustomLifetime, Location = new Point(18, 427)
            };
            _allowVisitorCustomLifetime.CheckedChanged += (_, _) => UpdatePresetFieldsEnabled();
            Controls.Add(_allowVisitorCustomLifetime);

            Controls.Add(new Label { Text = DesktopText.Get("presetLifetimes"), AutoSize = true, Location = new Point(18, 466) });
            _presetLifetimeBoxes = new TextBox[5];
            for (var index = 0; index < _presetLifetimeBoxes.Length; index++)
            {
                var value = _settings.PresetLifetimeHours[index];
                var box = new TextBox
                {
                    Text = value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    PlaceholderText = "h",
                    MaxLength = 5,
                    Bounds = GetButtonRowBounds(index, 5, ClientSize.Width, rowMargin, rowGap, 32, 491),
                    TextAlign = HorizontalAlignment.Center
                };
                AttachDigitsOnly(box);
                box.Leave += (_, _) => NormalizePresetLifetimeFields();
                _presetLifetimeBoxes[index] = box;
                Controls.Add(box);
            }
            UpdatePresetFieldsEnabled();

            _allowVisitorCustomDownloadCount = new CheckBox
            {
                Text = DesktopText.Get("allowCustomDownloadCount"), AutoSize = true,
                Checked = _settings.AllowVisitorCustomDownloadCount, Location = new Point(18, 533)
            };
            Controls.Add(_allowVisitorCustomDownloadCount);

            Controls.Add(new Label { Text = DesktopText.Get("maxUploadSpeed"), AutoSize = true, Location = new Point(18, 569) });
            _maxUploadSpeedMbps = new TextBox
            {
                Text = _settings.MaxUploadSpeedMbps?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                PlaceholderText = DesktopText.Get("maxUploadSpeedHint"), MaxLength = 10,
                Location = new Point(longInputX, 564), Size = new Size(longInputWidth, longInputHeight)
            };
            AttachDigitsOnly(_maxUploadSpeedMbps);
            Controls.Add(_maxUploadSpeedMbps);

            _enableChunkedUpload = new CheckBox
            {
                Text = DesktopText.Get("enableChunkedUpload"), AutoSize = true,
                Checked = _settings.EnableChunkedUpload, Location = new Point(18, 605)
            };
            Controls.Add(_enableChunkedUpload);

            Controls.Add(new Label { Text = DesktopText.Get("maxConcurrentUploads"), AutoSize = true, Location = new Point(18, 645) });
            _maxConcurrentUploads = new TextBox
            {
                Text = _settings.MaxConcurrentUploads?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                PlaceholderText = DesktopText.Get("maxConcurrentUploadsHint"), MaxLength = 32767,
                Location = new Point(longInputX, 640), Size = new Size(longInputWidth, longInputHeight)
            };
            AttachDigitsOnly(_maxConcurrentUploads, AppSettings.MaxConcurrentUploadsLimit, minimum: 1);
            Controls.Add(_maxConcurrentUploads);

            Controls.Add(new Label { Text = DesktopText.Get("maxDownloadSpeed"), AutoSize = true, Location = new Point(18, 685) });
            _maxDownloadSpeedMbps = new TextBox
            {
                Text = _settings.MaxDownloadSpeedMbps?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                PlaceholderText = DesktopText.Get("maxDownloadSpeedHint"), MaxLength = 10,
                Location = new Point(longInputX, 680), Size = new Size(longInputWidth, longInputHeight)
            };
            AttachDigitsOnly(_maxDownloadSpeedMbps);
            Controls.Add(_maxDownloadSpeedMbps);

            Controls.Add(new Label { Text = DesktopText.Get("maxConcurrentDownloads"), AutoSize = true, Location = new Point(18, 725) });
            _maxConcurrentDownloads = new TextBox
            {
                Text = _settings.MaxConcurrentDownloads?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                PlaceholderText = DesktopText.Get("maxConcurrentDownloadsHint"), MaxLength = 10,
                Location = new Point(longInputX, 720), Size = new Size(longInputWidth, longInputHeight)
            };
            AttachDigitsOnly(_maxConcurrentDownloads);
            Controls.Add(_maxConcurrentDownloads);

            Controls.Add(new Label { Text = DesktopText.Get("ipRestriction"), AutoSize = true, Location = new Point(18, 766) });
            _ipRestrictionMode = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = new Point(longInputX, 759), Size = new Size(longInputWidth, longInputHeight)
            };
            _ipRestrictionMode.Items.AddRange([
                DesktopText.Get("ipRestrictionDisabled"),
                DesktopText.Get("ipRestrictionWhitelist"),
                DesktopText.Get("ipRestrictionBlacklist")
            ]);
            _ipRestrictionMode.SelectedIndex = Math.Max(0, Array.IndexOf(IpRestrictionRules.Modes,
                _settings.IpRestrictionMode.ToLowerInvariant()));
            _ipRestrictionMode.SelectedIndexChanged += (_, _) => UpdateIpRestrictionEnabled();
            Controls.Add(_ipRestrictionMode);
            _ipRestrictionEntries = new PlaceholderMultilineTextBox
            {
                Text = _settings.IpRestrictionEntries,
                HintText = DesktopText.Get("ipRestrictionHint"),
                Multiline = true, AcceptsReturn = true, WordWrap = false,
                ScrollBars = ScrollBars.Vertical, MaxLength = 8192,
                Location = new Point(rowMargin, 795), Size = new Size(ClientSize.Width - rowMargin * 2, ipEntriesHeight)
            };
            Controls.Add(_ipRestrictionEntries);
            UpdateIpRestrictionEnabled();

            _enableCustomCss = new CheckBox
            {
                Text = DesktopText.Get("customCss"), AutoSize = true,
                Checked = _settings.EnableCustomCss, Location = new Point(18, customCssCheckTop)
            };
            Controls.Add(_enableCustomCss);
            _customCss = new TextBox
            {
                Text = _settings.CustomCss, Multiline = true, AcceptsReturn = true, WordWrap = false,
                ScrollBars = ScrollBars.Vertical, MaxLength = 1_000_000,
                Enabled = _enableCustomCss.Checked,
                Location = new Point(rowMargin, customCssTop),
                Size = new Size(ClientSize.Width - rowMargin * 2, ipEntriesHeight)
            };
            Controls.Add(_customCss);

            _enableCustomScript = new CheckBox
            {
                Text = DesktopText.Get("customScript"), AutoSize = true,
                Checked = _settings.EnableCustomScript, Location = new Point(18, customScriptCheckTop)
            };
            Controls.Add(_enableCustomScript);
            _customScript = new TextBox
            {
                Text = _settings.CustomScript, Multiline = true, AcceptsReturn = true, WordWrap = false,
                ScrollBars = ScrollBars.Vertical, MaxLength = 1_000_000,
                Enabled = _enableCustomScript.Checked,
                Location = new Point(rowMargin, customScriptTop),
                Size = new Size(ClientSize.Width - rowMargin * 2, ipEntriesHeight)
            };
            Controls.Add(_customScript);
            _enableCustomCss.CheckedChanged += (_, _) => _customCss.Enabled = _enableCustomCss.Checked;
            _enableCustomScript.CheckedChanged += (_, _) => _customScript.Enabled = _enableCustomScript.Checked;

            _saveButton = new Button
            {
                Text = DesktopText.Get("save"), DialogResult = DialogResult.None,
                Bounds = GetButtonRowBounds(0, 2, ClientSize.Width, rowMargin, rowGap, 38, saveTop)
            };
            _saveButton.Click += async (_, _) => await SaveChangesAsync();
            Controls.Add(_saveButton);

            var closeButton = new Button
            {
                Text = DesktopText.Get("close"), DialogResult = DialogResult.None,
                Bounds = GetButtonRowBounds(1, 2, ClientSize.Width, rowMargin, rowGap, 38, saveTop)
            };
            closeButton.Click += (_, _) => Close();
            Controls.Add(closeButton);
            foreach (Control control in Controls)
                if (control.Top >= 138 && control != _customDownloadAddress
                    && control != customDownloadAddressLabel && control != customDownloadAddressHelp
                    && control != _saveButton && control != closeButton)
                    control.Top += 40;

            Disposed += (_, _) =>
            {
                _deduplicationToolTip.Dispose();
                _clientIconToolTip.Dispose();
                settingsIcon.Dispose();
                helpFont.Dispose();
            };
            _ = CheckStoragePathSilentlyAsync();
            AcceptButton = _saveButton;
            CancelButton = closeButton;
            FormClosing += (_, e) =>
            {
                if (_allowClose || !HasUnsavedChanges()) return;
                if (ShowDiscardChangesPrompt() == DialogResult.Yes)
                {
                    _allowClose = true;
                    return;
                }

                e.Cancel = true;
            };
            ConfigureResponsiveLayout(closeButton);
        }

        private void UpdateIpRestrictionEnabled()
        {
            _ipRestrictionEntries.Enabled = _ipRestrictionMode.SelectedIndex != 0;
        }

        private void ConfigureResponsiveLayout(Button closeButton)
        {
            var preferredHeight = ClientSize.Height;
            var workingArea = Screen.FromPoint(Cursor.Position).WorkingArea;
            var nonClientHeight = Height - ClientSize.Height;
            var maxClientHeight = Math.Max(240, workingArea.Height - 40 - nonClientHeight);
            var clientHeight = Math.Min(preferredHeight, maxClientHeight);
            var footerY = clientHeight - 20 - _saveButton.Height;
            var fullContentHeight = _customScript.Bottom + 1;
            var needsScroll = preferredHeight > maxClientHeight;

            var contentPanel = new Panel
            {
                Location = Point.Empty,
                Size = new Size(ClientSize.Width, footerY),
                BackColor = SystemColors.Control,
                AutoScroll = needsScroll,
                AutoScrollMinSize = new Size(0, fullContentHeight)
            };
            foreach (var control in Controls.Cast<Control>()
                         .Where(control => control != _saveButton && control != closeButton).ToArray())
                contentPanel.Controls.Add(control);

            if (needsScroll)
            {
                var viewportWidth = ClientSize.Width - SystemInformation.VerticalScrollBarWidth;
                var buttonRows = contentPanel.Controls.OfType<Button>()
                    .GroupBy(button => button.Top)
                    .Where(row => row.Count() > 1 && row.Key != _browseClientIconButton.Top)
                    .Select(row => row.OrderBy(button => button.Left).ToArray())
                    .ToArray();
                var groupedButtons = buttonRows.SelectMany(row => row).ToHashSet();

                foreach (Control control in contentPanel.Controls)
                {
                    if (control is Button) continue;
                    var rightMargin = Math.Max(0, ClientSize.Width - control.Right);
                    var maxWidth = viewportWidth - control.Left - rightMargin;
                    if (control.Width > maxWidth)
                        control.Width = Math.Max(1, maxWidth);
                }

                var alignedInputWidth = _webDisplayName.Width;
                if (alignedInputWidth % 2 != 0)
                {
                    alignedInputWidth--;
                    foreach (Control control in contentPanel.Controls.Cast<Control>()
                                 .Where(control => control.Left == _webDisplayName.Left
                                     && control.Width == _webDisplayName.Width))
                        control.Width = alignedInputWidth;
                }

                foreach (var rowButtons in buttonRows)
                {
                    for (var index = 0; index < rowButtons.Length; index++)
                        rowButtons[index].Bounds = GetButtonRowBounds(index, rowButtons.Length,
                            viewportWidth, 18, 12, rowButtons[index].Height, rowButtons[index].Top);
                }

                const int iconButtonGap = 12;
                var iconButtonWidth = (_webDisplayName.Width - iconButtonGap) / 2;
                _browseClientIconButton.Bounds = new Rectangle(_webDisplayName.Left,
                    _browseClientIconButton.Top, iconButtonWidth, _browseClientIconButton.Height);
                _restoreDefaultClientIconButton.Bounds = new Rectangle(
                    _webDisplayName.Left + iconButtonWidth + iconButtonGap,
                    _restoreDefaultClientIconButton.Top, iconButtonWidth, _restoreDefaultClientIconButton.Height);

                foreach (var button in contentPanel.Controls.OfType<Button>().Where(button => !groupedButtons.Contains(button)
                             && button != _browseClientIconButton && button != _restoreDefaultClientIconButton))
                {
                    var rightMargin = Math.Max(0, ClientSize.Width - button.Right);
                    var maxWidth = viewportWidth - button.Left - rightMargin;
                    if (button.Width > maxWidth)
                        button.Width = Math.Max(1, maxWidth);
                }

                contentPanel.HorizontalScroll.Enabled = false;
                contentPanel.HorizontalScroll.Maximum = 0;
            }

            Controls.Add(contentPanel);
            ClientSize = new Size(ClientSize.Width, clientHeight);
            _saveButton.Bounds = GetButtonRowBounds(0, 2, ClientSize.Width, 18, 12, 38, footerY);
            closeButton.Bounds = GetButtonRowBounds(1, 2, ClientSize.Width, 18, 12, 38, footerY);
            _saveButton.BringToFront();
            closeButton.BringToFront();
        }

        private static string NormalizeIpRuleText(string value) => string.Join(Environment.NewLine,
            value.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n')
                .Select(line => line.Trim()).Where(line => line.Length > 0));

        private bool HasUnsavedChanges() => _autoStart.Checked != _originalAutoStart || HasConfigChanges();

        private bool HasConfigChanges()
        {
            var listenIp = _listenIp.Text.Trim();
            var storagePath = string.IsNullOrWhiteSpace(_storagePath.Text) ? "/" : _storagePath.Text.Trim();
            return !string.Equals(_webDisplayName.Text, _originalSettings.WebDisplayName, StringComparison.Ordinal)
                || !string.Equals(_customDownloadAddress.Text, _originalSettings.CustomDownloadAddress, StringComparison.Ordinal)
                || !string.Equals(_settings.ClientIconData, _originalSettings.ClientIconData, StringComparison.Ordinal)
                || !string.Equals(_settings.ClientIconMimeType, _originalSettings.ClientIconMimeType, StringComparison.Ordinal)
                || !string.Equals(listenIp, _originalSettings.ListenIp, StringComparison.OrdinalIgnoreCase)
                || GetOptionalSettingValue(_port, 1, 65535) != _originalSettings.Port
                || !string.Equals(storagePath, _originalSettings.StoragePath, StringComparison.OrdinalIgnoreCase)
                || _useDeduplication.Checked != _originalSettings.UseDeduplication
                || GetOptionalSettingValue(_maxFileSizeMb, 1, 1048576) != _originalSettings.MaxFileSizeMb
                || GetOptionalSettingValue(_maxLifetimeHours, 1, 87600) != _originalSettings.MaxLifetimeHours
                || GetOptionalSettingValue(_maxUploadSpeedMbps, 0, int.MaxValue) != _originalSettings.MaxUploadSpeedMbps
                || _enableChunkedUpload.Checked != _originalSettings.EnableChunkedUpload
                || GetOptionalBoundedSettingValue(_maxConcurrentUploads, 1, AppSettings.MaxConcurrentUploadsLimit) != _originalSettings.MaxConcurrentUploads
                || GetOptionalSettingValue(_maxDownloadSpeedMbps, 0, int.MaxValue) != _originalSettings.MaxDownloadSpeedMbps
                || GetOptionalSettingValue(_maxConcurrentDownloads, 0, int.MaxValue) != _originalSettings.MaxConcurrentDownloads
                || _allowVisitorCustomLifetime.Checked != _originalSettings.AllowVisitorCustomLifetime
                || _allowVisitorCustomDownloadCount.Checked != _originalSettings.AllowVisitorCustomDownloadCount
                || !string.Equals(IpRestrictionRules.Modes.ElementAtOrDefault(_ipRestrictionMode.SelectedIndex),
                    _originalSettings.IpRestrictionMode, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(NormalizeIpRuleText(_ipRestrictionEntries.Text),
                    NormalizeIpRuleText(_originalSettings.IpRestrictionEntries), StringComparison.Ordinal)
                || _enableCustomCss.Checked != _originalSettings.EnableCustomCss
                || !string.Equals(_customCss.Text, _originalSettings.CustomCss, StringComparison.Ordinal)
                || _enableCustomScript.Checked != _originalSettings.EnableCustomScript
                || !string.Equals(_customScript.Text, _originalSettings.CustomScript, StringComparison.Ordinal)
                || !_presetLifetimeBoxes.Select(box => int.TryParse(box.Text, NumberStyles.None,
                        CultureInfo.InvariantCulture, out var value) ? (int?)value : null)
                    .SequenceEqual(_originalSettings.PresetLifetimeHours);
        }

        private DialogResult ShowDiscardChangesPrompt()
        {
            using var prompt = new Form
            {
                Text = DesktopText.Get("discardTitle"),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false,
                MaximizeBox = false,
                ShowInTaskbar = false,
                ClientSize = new Size(470, 160)
            };
            prompt.Controls.Add(new Label
            {
                Text = DesktopText.Get("discardBody"),
                AutoSize = false,
                Location = new Point(18, 20),
                Size = new Size(434, 48)
            });
            var abandon = new Button
            {
                Text = DesktopText.Get("discardChanges"), DialogResult = DialogResult.Yes,
                Bounds = GetButtonRowBounds(0, 2, prompt.ClientSize.Width, 18, 12, 36, 100)
            };
            var returnButton = new Button
            {
                Text = DesktopText.Get("returnToSettings"), DialogResult = DialogResult.No,
                Bounds = GetButtonRowBounds(1, 2, prompt.ClientSize.Width, 18, 12, 36, 100)
            };
            prompt.Controls.Add(abandon);
            prompt.Controls.Add(returnButton);
            prompt.AcceptButton = returnButton;
            prompt.CancelButton = returnButton;
            prompt.ActiveControl = returnButton;
            return prompt.ShowDialog(this);
        }

        private void BrowseStoragePath()
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = DesktopText.Get("storagePath"),
                SelectedPath = AppSettings.ResolveStoragePath(_storagePath.Text),
                ShowNewFolderButton = true
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;

            SetStoragePathAndCheck(dialog.SelectedPath);
        }

        private void BrowseClientIcon()
        {
            using var dialog = new OpenFileDialog
            {
                Title = DesktopText.Get("browseClientIcon"),
                Filter = DesktopText.Get("clientIconFilter"),
                CheckFileExists = true,
                Multiselect = false
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;

            try
            {
                var mimeType = Path.GetExtension(dialog.FileName).ToLowerInvariant() switch
                {
                    ".ico" => "image/x-icon",
                    ".png" => "image/png",
                    _ => string.Empty
                };
                var bytes = File.ReadAllBytes(dialog.FileName);
                var encoded = Convert.ToBase64String(bytes);
                if (!AppIconAssets.TryDecode(encoded, mimeType, out _))
                {
                    DesktopDialogs.Notice(DesktopText.Get("invalidClientIcon"), DesktopText.Get("settings"),
                        DesktopText.CurrentLanguage, MessageBoxIcon.Warning);
                    return;
                }

                _settings.ClientIconData = encoded;
                _settings.ClientIconMimeType = mimeType;
                UpdateClientIconButtons();
            }
            catch (Exception ex)
            {
                DesktopDialogs.Notice(ex.Message, DesktopText.Get("settings"),
                    DesktopText.CurrentLanguage, MessageBoxIcon.Error);
            }
        }

        private void ConfirmRestoreDefaultClientIcon()
        {
            if (string.IsNullOrEmpty(_settings.ClientIconData)) return;
            if (!DesktopDialogs.Confirm(DesktopText.Get("resetStoragePathPrompt"),
                    DesktopText.Get("resetStoragePathTitle"), DesktopText.CurrentLanguage))
                return;

            _settings.ClientIconData = string.Empty;
            _settings.ClientIconMimeType = string.Empty;
            UpdateClientIconButtons();
        }

        private void UpdateClientIconButtons()
        {
            var hasCustomIcon = !string.IsNullOrEmpty(_settings.ClientIconData);
            _restoreDefaultClientIconButton.Enabled = hasCustomIcon;
            _clientIconToolTip.SetToolTip(_browseClientIconButton,
                DesktopText.Get(hasCustomIcon ? "customIconSelected" : "defaultIconSelected"));
        }

        private static Rectangle GetButtonRowBounds(int index, int count, int totalWidth, int margin, int gap, int height, int y)
        {
            var availableWidth = totalWidth - margin * 2 - gap * (count - 1);
            var buttonWidth = availableWidth / count;
            var remainder = availableWidth % count;
            var width = buttonWidth + (index < remainder ? 1 : 0);
            var x = margin + index * (buttonWidth + gap) + Math.Min(index, remainder);
            return new Rectangle(x, y, width, height);
        }

        private void UpdatePresetFieldsEnabled()
        {
            foreach (var box in _presetLifetimeBoxes)
                box.Enabled = !_allowVisitorCustomLifetime.Checked;
        }

        private void NormalizePresetLifetimeFields()
        {
            var maximum = GetSettingValue(_maxLifetimeHours, 168, 1, 87600);
            var values = _presetLifetimeBoxes
                .Select(box => int.TryParse(box.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                    && value > 0 && value < maximum ? (int?)value : null)
                .Where(value => value.HasValue)
                .Select(value => value!.Value)
                .Distinct()
                .OrderBy(value => value)
                .Take(5)
                .ToArray();

            for (var index = 0; index < _presetLifetimeBoxes.Length; index++)
            {
                var sortedText = index < values.Length ? values[index].ToString(CultureInfo.InvariantCulture) : string.Empty;
                if (!string.Equals(_presetLifetimeBoxes[index].Text, sortedText, StringComparison.Ordinal))
                    _presetLifetimeBoxes[index].Text = sortedText;
            }
        }

        private int?[] GetPresetLifetimeValues()
        {
            NormalizePresetLifetimeFields();
            return _presetLifetimeBoxes.Select(box =>
                int.TryParse(box.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                    ? (int?)value : null).ToArray();
        }

        private static int GetSettingValue(TextBox box, int emptyValue, int minimum, int maximum)
        {
            if (string.IsNullOrWhiteSpace(box.Text)) return emptyValue;
            return int.TryParse(box.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                && value >= minimum && value <= maximum ? value : emptyValue;
        }

        private static int? GetOptionalSettingValue(TextBox box, int minimum, int maximum) =>
            HasValue(box) ? GetSettingValue(box, minimum, minimum, maximum) : null;

        private static int? GetOptionalBoundedSettingValue(TextBox box, int minimum, int maximum)
        {
            if (!HasValue(box)) return null;
            if (int.TryParse(box.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                && value >= minimum && value <= maximum) return value;
            box.Clear();
            box.Tag = string.Empty;
            return null;
        }

        private static void AttachDigitsOnly(TextBox box, int? maximum = null, int minimum = 0)
        {
            box.Tag = box.Text;
            box.KeyPress += (_, e) =>
            {
                if (!char.IsControl(e.KeyChar) && !char.IsAsciiDigit(e.KeyChar)) e.Handled = true;
            };
            box.TextChanged += (_, _) =>
            {
                var validInteger = box.Text.Length == 0 || box.Text.All(char.IsAsciiDigit)
                    && (maximum.HasValue
                        || int.TryParse(box.Text, NumberStyles.None, CultureInfo.InvariantCulture, out _));
                if (validInteger && box.Text.All(char.IsAsciiDigit))
                {
                    box.Tag = box.Text;
                    return;
                }
                var caret = box.SelectionStart;
                box.Text = box.Tag as string ?? string.Empty;
                box.SelectionStart = Math.Min(caret, box.Text.Length);
            };
            if (maximum.HasValue || minimum > 0)
            {
                box.Leave += (_, _) =>
                {
                    if (box.Text.Length == 0) return;
                    var normalized = box.Text.TrimStart('0');
                    var exceedsMaximum = false;
                    if (maximum.HasValue)
                    {
                        var maximumText = maximum.Value.ToString(CultureInfo.InvariantCulture);
                        exceedsMaximum = normalized.Length > maximumText.Length
                            || normalized.Length == maximumText.Length
                                && string.CompareOrdinal(normalized, maximumText) > 0;
                    }
                    var minimumText = minimum.ToString(CultureInfo.InvariantCulture);
                    var belowMinimum = minimum > 0 && (normalized.Length == 0
                        || normalized.Length < minimumText.Length
                        || normalized.Length == minimumText.Length
                            && string.CompareOrdinal(normalized, minimumText) < 0);
                    if (exceedsMaximum || belowMinimum)
                    {
                        box.Clear();
                        box.Tag = string.Empty;
                    }
                };
            }
        }

        private static bool HasValue(TextBox box) => !string.IsNullOrWhiteSpace(box.Text);

        private static int?[] CopyPresetSlots(int?[]? values)
        {
            var result = new int?[5];
            if (values is not null) Array.Copy(values, result, Math.Min(values.Length, result.Length));
            return result;
        }

        private void SetStoragePathAndCheck(string path)
        {
            _storageCheckVersion++;
            _lastCheckedPath = null;
            _lastStorageCheckPassed = null;
            _lastStorageCheckError = null;
            var configuredPath = string.IsNullOrWhiteSpace(path) || string.Equals(path, "/", StringComparison.Ordinal)
                ? "/" : path;
            _storagePath.Text = string.Equals(configuredPath, "/", StringComparison.Ordinal) ? string.Empty : configuredPath;
            _settings.StoragePath = configuredPath;
            _ = CheckStoragePathSilentlyAsync();
        }

        private void ConfirmResetStoragePath()
        {
            if (!DesktopDialogs.Confirm(DesktopText.Get("resetStoragePathPrompt"),
                    DesktopText.Get("resetStoragePathTitle"), DesktopText.CurrentLanguage))
            {
                return;
            }

            SetStoragePathAndCheck("/");
        }

        private async Task<(bool Passed, string Error)> CheckStoragePathSilentlyAsync()
        {
            var path = string.IsNullOrWhiteSpace(_storagePath.Text) ? "/" : _storagePath.Text.Trim();
            var checkVersion = ++_storageCheckVersion;
            _lastCheckedPath = null;
            _lastStorageCheckPassed = null;
            _lastStorageCheckError = null;
            var checkTask = Task.Run(() =>
            {
                var passed = AppSettings.TryEnsureStorageAccessible(path, out var error);
                return (Passed: passed, Error: error);
            });
            _storageCheckTask = checkTask;
            _storageCheckTaskPath = path;
            var result = await checkTask;
            if (checkVersion == _storageCheckVersion && !IsDisposed)
            {
                _lastCheckedPath = path;
                _lastStorageCheckPassed = result.Passed;
                _lastStorageCheckError = result.Error;
            }
            return result;
        }

        private async Task SaveChangesAsync()
        {
            var listenIp = _listenIp.Text.Trim();
            if (listenIp.Length > 0 && !IPAddress.TryParse(listenIp, out _))
            {
                DesktopDialogs.Notice(DesktopText.Get("invalidListenIp"), DesktopText.Get("settings"),
                    DesktopText.CurrentLanguage, MessageBoxIcon.Warning);
                _listenIp.Focus();
                return;
            }

            if (!IpRestrictionRules.TryNormalizeEntries(_ipRestrictionEntries.Text, out var normalizedRules))
            {
                DesktopDialogs.Notice(DesktopText.Get("invalidIpRule"), DesktopText.Get("settings"),
                    DesktopText.CurrentLanguage, MessageBoxIcon.Warning);
                _ipRestrictionEntries.Focus();
                return;
            }

            _settings.WebDisplayName = _webDisplayName.Text;
            _settings.CustomDownloadAddress = _customDownloadAddress.Text;
            _settings.StoragePath = string.IsNullOrWhiteSpace(_storagePath.Text) ? "/" : _storagePath.Text.Trim();
            _settings.UseDeduplication = _useDeduplication.Checked;
            _settings.ListenIp = listenIp;
            _settings.Port = GetOptionalSettingValue(_port, 1, 65535);
            _settings.MaxFileSizeMb = GetOptionalSettingValue(_maxFileSizeMb, 1, 1048576);
            _settings.MaxLifetimeHours = GetOptionalSettingValue(_maxLifetimeHours, 1, 87600);
            _settings.MaxUploadSpeedMbps = GetOptionalSettingValue(_maxUploadSpeedMbps, 0, int.MaxValue);
            _settings.EnableChunkedUpload = _enableChunkedUpload.Checked;
            _settings.MaxConcurrentUploads = GetOptionalBoundedSettingValue(
                _maxConcurrentUploads, 1, AppSettings.MaxConcurrentUploadsLimit);
            _settings.MaxDownloadSpeedMbps = GetOptionalSettingValue(_maxDownloadSpeedMbps, 0, int.MaxValue);
            _settings.MaxConcurrentDownloads = GetOptionalSettingValue(_maxConcurrentDownloads, 0, int.MaxValue);
            _settings.AllowVisitorCustomLifetime = _allowVisitorCustomLifetime.Checked;
            _settings.AllowVisitorCustomDownloadCount = _allowVisitorCustomDownloadCount.Checked;
            _settings.PresetLifetimeHours = GetPresetLifetimeValues();
            _settings.IpRestrictionMode = IpRestrictionRules.Modes[_ipRestrictionMode.SelectedIndex];
            _settings.IpRestrictionEntries = normalizedRules;
            _settings.EnableCustomCss = _enableCustomCss.Checked;
            _settings.CustomCss = _customCss.Text;
            _settings.EnableCustomScript = _enableCustomScript.Checked;
            _settings.CustomScript = _customScript.Text;

            var configChanged = HasConfigChanges();
            var autoStartChanged = _autoStart.Checked != _originalAutoStart;
            if (configChanged)
            {
                _saveButton.Enabled = false;
                var targetPath = _settings.StoragePath;
                (bool Passed, string Error) storageCheck;
                if (string.Equals(_lastCheckedPath, targetPath, StringComparison.OrdinalIgnoreCase)
                    && _lastStorageCheckPassed.HasValue)
                {
                    storageCheck = (_lastStorageCheckPassed.Value, _lastStorageCheckError ?? string.Empty);
                }
                else if (string.Equals(_storageCheckTaskPath, targetPath, StringComparison.OrdinalIgnoreCase)
                    && _storageCheckTask is not null)
                {
                    storageCheck = await _storageCheckTask;
                }
                else
                {
                    storageCheck = await CheckStoragePathSilentlyAsync();
                }
                _saveButton.Enabled = true;

                DesktopDialogs.Notice(DesktopText.Get("restartPrompt"), DesktopText.Get("settings"),
                    DesktopText.CurrentLanguage, MessageBoxIcon.Information);

                if (!storageCheck.Passed && ShowDirectoryWarning() != DialogResult.OK)
                {
                    _lastCheckedPath = null;
                    _lastStorageCheckPassed = null;
                    _lastStorageCheckError = null;
                    SetStoragePathAndCheck(_settings.StoragePath);
                    return;
                }
            }

            if (_save(_settings, autoStartChanged, _autoStart.Checked, configChanged))
            {
                _allowClose = true;
                DialogResult = DialogResult.OK;
                Close();
            }
        }

        private DialogResult ShowDirectoryWarning()
        {
            using var warning = new Form
            {
                Text = DesktopText.Get("directoryWarningTitle"),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false,
                MaximizeBox = false,
                ShowInTaskbar = false,
                ClientSize = new Size(470, 150)
            };
            warning.Controls.Add(new Label
            {
                Text = DesktopText.Get("directoryWarningBody"),
                AutoSize = false,
                Location = new Point(18, 20),
                Size = new Size(434, 48)
            });
            var confirm = new Button
            {
                Text = DesktopText.Get("continueSave"), DialogResult = DialogResult.OK,
                Bounds = GetButtonRowBounds(0, 2, warning.ClientSize.Width, 18, 12, 36, 92)
            };
            var checkAgain = new Button
            {
                Text = DesktopText.Get("checkAgain"), DialogResult = DialogResult.Retry,
                Bounds = GetButtonRowBounds(1, 2, warning.ClientSize.Width, 18, 12, 36, 92)
            };
            warning.Controls.Add(confirm);
            warning.Controls.Add(checkAgain);
            warning.AcceptButton = checkAgain;
            warning.CancelButton = checkAgain;
            warning.ActiveControl = checkAgain;
            return warning.ShowDialog(this);
        }
    }

    internal sealed class PlaceholderMultilineTextBox : TextBox
    {
        private const int WmPaint = 0x000F;
        private bool _wasEmpty = true;

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public string HintText { get; set; } = string.Empty;

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            _wasEmpty = TextLength == 0;
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            var isEmpty = TextLength == 0;
            if (isEmpty != _wasEmpty)
            {
                _wasEmpty = isEmpty;
                Invalidate();
            }
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            if (TextLength == 0) Invalidate();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (TextLength == 0) Invalidate();
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg != WmPaint || TextLength != 0 || string.IsNullOrEmpty(HintText) || !IsHandleCreated) return;

            var bounds = ClientRectangle;
            bounds.Inflate(-4, -3);
            if (bounds.Width <= 0 || bounds.Height <= 0) return;

            using var graphics = Graphics.FromHwnd(Handle);
            TextRenderer.DrawText(
                graphics,
                HintText,
                Font,
                bounds,
                SystemColors.GrayText,
                TextFormatFlags.Top | TextFormatFlags.Left | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
        }
    }

    internal static class DesktopIconAssets
    {
        private const string ErrorResourceName = "FrostPeak.Relayer.relayer-err.ico";
        private const string AboutLogoResourceName = "FrostPeak.Relayer.studio-logo.png";
        private static readonly byte[] ErrorIconBytes = AppIconAssets.LoadResourceBytes(ErrorResourceName);

        public static Icon CreateDefaultIcon() => CreateIcon(AppIconAssets.GetDefaultIconBytes());

        public static Icon CreateErrorIcon() => CreateIcon(ErrorIconBytes);

        public static Image CreateAboutLogo()
        {
            var bytes = AppIconAssets.LoadResourceBytes(AboutLogoResourceName);
            using var stream = new MemoryStream(bytes, writable: false);
            using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
            return new Bitmap(image);
        }

        private static Icon CreateIcon(byte[] iconBytes)
        {
            using var stream = new MemoryStream(iconBytes, writable: false);
            using var icon = new Icon(stream);
            return (Icon)icon.Clone();
        }
    }
}

using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace VppEasyBuilder
{
    /// <summary>
    /// BYOK provider settings dialog. Edits a copy of the live <see cref="AppSettings"/> and only
    /// commits (persists + signals success) when the user clicks Save, so Cancel leaves the running
    /// app untouched.
    /// </summary>
    public partial class SettingsWindow : Window
    {
        private readonly AppSettings _settings;

        public SettingsWindow(AppSettings settings)
        {
            InitializeComponent();
            _settings = settings;

            TxtBaseUrl.Text = settings.BaseUrl;
            PwdApiKey.Password = settings.ApiKey;
            TxtModel.Text = settings.Model;
            TxtDriverPath.Text = settings.DriverPath;

            BtnSave.Click += BtnSave_Click;
            BtnCancel.Click += (s, e) => { DialogResult = false; Close(); };
            BtnBrowseDriver.Click += BtnBrowseDriver_Click;
            BtnTest.Click += BtnTest_Click;
        }

        private async void BtnTest_Click(object sender, RoutedEventArgs e)
        {
            BtnTest.IsEnabled = false;
            SetStatus("Testing…", "#CCCCCC");
            try
            {
                var result = await ApiConnectionTester.TestAsync(
                    TxtBaseUrl.Text, PwdApiKey.Password, TxtModel.Text);
                SetStatus((result.Ok ? "✓  " : "✗  ") + result.Message,
                    result.Ok ? "#4ADE80" : "#F87171");
            }
            catch (System.Exception ex)
            {
                SetStatus("✗  " + ex.Message, "#F87171");
            }
            finally
            {
                BtnTest.IsEnabled = true;
            }
        }

        private void SetStatus(string text, string colorHex)
        {
            TxtTestStatus.Text = text;
            TxtTestStatus.Foreground = (Brush)new BrushConverter().ConvertFromString(colorHex);
        }

        private void BtnBrowseDriver_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Filter = "VppDriver (VppDriver.exe)|VppDriver.exe|Executables (*.exe)|*.exe",
                Title = "Locate VppDriver.exe"
            };
            if (dlg.ShowDialog() == true) TxtDriverPath.Text = dlg.FileName;
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            _settings.BaseUrl = TxtBaseUrl.Text.Trim();
            _settings.ApiKey = PwdApiKey.Password;
            _settings.Model = TxtModel.Text.Trim();
            _settings.DriverPath = TxtDriverPath.Text.Trim();

            try
            {
                _settings.Save();
            }
            catch (System.Exception ex)
            {
                MessageBox.Show(this, $"Failed to save settings:\n{ex.Message}",
                    "Settings", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            DialogResult = true;
            Close();
        }
    }
}

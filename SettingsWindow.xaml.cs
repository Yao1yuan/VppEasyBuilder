using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace VppEasyBuilder
{
    public partial class SettingsWindow : Window
    {
        private readonly AppSettings _settings;

        public SettingsWindow(AppSettings settings)
        {
            InitializeComponent();
            _settings = settings;

            TxtKiroPath.Text = settings.KiroPath;
            CmbModel.Text = settings.Model;
            TxtDriverPath.Text = settings.DriverPath;

            BtnSave.Click += BtnSave_Click;
            BtnCancel.Click += (s, e) => { DialogResult = false; Close(); };
            BtnBrowseDriver.Click += BtnBrowseDriver_Click;
            BtnTest.Click += BtnTest_Click;
            BtnBrowseKiro.Click += (s, e) =>
            {
                var dlg = new OpenFileDialog { Filter = "Kiro CLI (kiro-cli.exe)|kiro-cli.exe", Title = "Locate Kiro CLI" };
                if (dlg.ShowDialog() == true) TxtKiroPath.Text = dlg.FileName;
            };
            Loaded += BtnTest_Click;
        }

        private async void BtnTest_Click(object sender, RoutedEventArgs e)
        {
            BtnTest.IsEnabled = false;
            SetStatus("Loading Kiro models…", "#CCCCCC");
            try
            {
                var models = await KiroCli.ListModelsAsync(TxtKiroPath.Text.Trim());
                string selected = CmbModel.Text;
                CmbModel.ItemsSource = models;
                CmbModel.Text = selected;
                SetStatus($"Loaded {models.Count} Kiro models. Select a model and Save.", "#4ADE80");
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
            if (KiroCli.ResolveExecutable(TxtKiroPath.Text.Trim()) == null)
            {
                SetStatus("Kiro CLI not found. Select kiro-cli.exe or correct PATH.", "#F87171");
                return;
            }
            _settings.KiroPath = TxtKiroPath.Text.Trim();
            _settings.Model = CmbModel.Text.Trim();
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

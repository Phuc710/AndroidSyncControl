using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using AndroidSyncControl.Infrastructure.Virtualization.SetupWizard;
using AndroidSyncControl.UI.ViewModels;

namespace AndroidSyncControl.UI.Controls
{
    public partial class AvdManagerPanel : UserControl
    {
        private AvdManagementViewModel? _vm;

        public AvdManagerPanel()
        {
            InitializeComponent();
        }

        public void BindViewModel(AvdManagementViewModel vm)
        {
            _vm = vm ?? throw new ArgumentNullException(nameof(vm));
            DataContext = _vm;
        }

        private async void BtnRefreshAvds_Click(object sender, RoutedEventArgs e)
        {
            await SafeRefreshAsync(forceRefresh: false);
        }

        private async void BtnForceRescanAvds_Click(object sender, RoutedEventArgs e)
        {
            await SafeRefreshAsync(forceRefresh: true);
        }

        private async Task SafeRefreshAsync(bool forceRefresh)
        {
            if (_vm is null) return;
            try
            {
                await _vm.RefreshAsync(forceRefresh: forceRefresh);
            }
            catch (OperationCanceledException)
            {
                // Superseded by newer user refresh or disposal
            }
        }

        private async void BtnRunFullWizard_Click(object sender, RoutedEventArgs e)
        {
            if (_vm is null) return;
            try
            {
                await _vm.RunFullSetupWizardAsync();
            }
            catch (OperationCanceledException) { }
        }

        private async void BtnResetWizardCheckpoint_Click(object sender, RoutedEventArgs e)
        {
            if (_vm is null) return;
            try
            {
                await _vm.RunSetupMenuAsync(SetupMenuOption.ResetSetupCheckpoints);
            }
            catch (OperationCanceledException) { }
        }

        private async void BtnWizardMenu_Click(object sender, RoutedEventArgs e)
        {
            if (_vm is null) return;
            if (sender is Button btn && btn.Tag is string tagStr && int.TryParse(tagStr, out int optNum))
            {
                var option = (SetupMenuOption)optNum;
                try
                {
                    await _vm.RunSetupMenuAsync(option);
                }
                catch (OperationCanceledException) { }
            }
        }
    }
}


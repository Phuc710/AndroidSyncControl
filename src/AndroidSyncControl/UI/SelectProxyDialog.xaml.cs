using System.Linq;
using System.Windows;
using AndroidSyncControl.Services.Proxy;

namespace AndroidSyncControl.UI
{
    public partial class SelectProxyDialog : Window
    {
        public ProxyItem? SelectedProxy { get; private set; }
        public bool AutoPickBest { get; private set; } = false;

        public SelectProxyDialog(string deviceSerial)
        {
            InitializeComponent();
            txtTitle.Text = $"Chọn Proxy Cho {deviceSerial}";

            var list = ProxyPoolService.Instance.Proxies.ToList();
            lstProxies.ItemsSource = list;

            if (list.Count > 0)
            {
                var live = list.FirstOrDefault(p => p.Status == ProxyStatus.Live) ?? list[0];
                lstProxies.SelectedItem = live;
            }
        }

        private void chkAutoBest_Checked(object sender, RoutedEventArgs e)
        {
            AutoPickBest = true;
            lstProxies.IsEnabled = false;
        }

        private void chkAutoBest_Unchecked(object sender, RoutedEventArgs e)
        {
            AutoPickBest = false;
            lstProxies.IsEnabled = true;
        }

        private void btnAssign_Click(object sender, RoutedEventArgs e)
        {
            if (AutoPickBest)
            {
                DialogResult = true;
                Close();
                return;
            }

            if (lstProxies.SelectedItem is ProxyItem item)
            {
                SelectedProxy = item;
                DialogResult = true;
                Close();
            }
            else
            {
                MessageBox.Show(this, "Vui lòng chọn 1 proxy từ danh sách!", "Thông báo", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void btnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using AndroidSyncControl.Services.Proxy;
using Microsoft.Win32;

namespace AndroidSyncControl.UI
{
    public partial class ImportProxyDialog : Window
    {
        public List<ProxyItem> ImportedItems { get; } = new();

        public ImportProxyDialog()
        {
            InitializeComponent();
            txtProxyInput.TextChanged += (s, e) => UpdateCount();
        }

        private void UpdateCount()
        {
            var lines = txtProxyInput.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int count = 0;
            foreach (var line in lines)
            {
                if (ProxyItem.Parse(line) != null) count++;
            }
            txtImportCount.Text = $"{count} proxy hợp lệ được nhận diện";
        }

        private void btnImportFile_Click(object sender, RoutedEventArgs e)
        {
            var ofd = new OpenFileDialog
            {
                Filter = "Text Files (*.txt)|*.txt|All Files (*.*)|*.*",
                Title = "Chọn file danh sách proxy"
            };
            if (ofd.ShowDialog(this) == true)
            {
                try
                {
                    string content = File.ReadAllText(ofd.FileName);
                    txtProxyInput.Text = content;
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, $"Lỗi khi đọc file: {ex.Message}", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private void btnAdd_Click(object sender, RoutedEventArgs e)
        {
            var lines = txtProxyInput.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            ImportedItems.Clear();
            foreach (var line in lines)
            {
                var item = ProxyItem.Parse(line);
                if (item != null)
                {
                    ImportedItems.Add(item);
                }
            }

            if (ImportedItems.Count == 0)
            {
                MessageBox.Show(this, "Không có proxy hợp lệ nào được tìm thấy. Vui lòng kiểm tra lại định dạng!", "Thông báo", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            DialogResult = true;
            Close();
        }

        private void btnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}

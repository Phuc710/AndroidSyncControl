using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace AndroidSyncControl.UI.ViewModels
{
    /// <summary>
    /// ViewModel for a single connected Android device row in the device list DataGrid.
    /// All properties are INPC-bound and queried dynamically at runtime (KR-06: Zero Hardcoding).
    /// </summary>
    public class DeviceItemViewModel : INotifyPropertyChanged
    {
        // ── Core Identity ────────────────────────────────────────────────────
        private bool   _isSelected      = true;
        private string _serial          = string.Empty;
        private string _brand           = string.Empty;
        private string _model           = string.Empty;
        private string _androidVersion  = "Android";
        private string _androidId       = "---";
        private string _socChip         = string.Empty;
        private string _batteryLevel    = "---";
        private string _serialHw        = string.Empty;

        // ── Network ──────────────────────────────────────────────────────────
        private string _assignedProxy   = "---";
        private string _assignedProfile = "Mặc định";
        private string _networkType     = "Unknown";
        private string _ipAddress       = "---";

        // ── State ────────────────────────────────────────────────────────────
        private string _status          = "Sẵn sàng";
        private string _statusColor     = "#10B981";
        private int    _progress        = 0;
        private bool   _isBusy         = false;
        private bool   _isCurrentMirror = false;

        // ── Properties ───────────────────────────────────────────────────────
        public bool IsSelected
        {
            get => _isSelected;
            set { _isSelected = value; OnPropertyChanged(); }
        }

        public string Serial
        {
            get => _serial;
            set { _serial = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayName)); }
        }

        public string Brand
        {
            get => _brand;
            set { _brand = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayName)); }
        }

        public string Model
        {
            get => _model;
            set { _model = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayName)); }
        }

        public string AndroidVersion
        {
            get => _androidVersion;
            set { _androidVersion = value; OnPropertyChanged(); }
        }

        public string AndroidId
        {
            get => _androidId;
            set { _androidId = value; OnPropertyChanged(); }
        }

        public string SocChip
        {
            get => _socChip;
            set { _socChip = value; OnPropertyChanged(); }
        }

        public string BatteryLevel
        {
            get => _batteryLevel;
            set { _batteryLevel = value; OnPropertyChanged(); }
        }

        public string SerialHw
        {
            get => _serialHw;
            set { _serialHw = value; OnPropertyChanged(); }
        }

        public string AssignedProxy
        {
            get => _assignedProxy;
            set { _assignedProxy = value; OnPropertyChanged(); }
        }

        public string AssignedProfile
        {
            get => _assignedProfile;
            set { _assignedProfile = value; OnPropertyChanged(); }
        }

        /// <summary>Human-readable label: "SAMSUNG SM-A025F (R9HR6046KPB)"</summary>
        public string DisplayName => string.IsNullOrEmpty(Model)
            ? Serial
            : string.IsNullOrEmpty(Brand)
                ? $"{Model} ({Serial})"
                : $"{Brand.ToUpperInvariant()} {Model} ({Serial})";

        public string NetworkType
        {
            get => _networkType;
            set { _networkType = value; OnPropertyChanged(); }
        }

        public string IpAddress
        {
            get => _ipAddress;
            set { _ipAddress = value; OnPropertyChanged(); }
        }

        public string Status
        {
            get => _status;
            set { _status = value; OnPropertyChanged(); }
        }

        public string StatusColor
        {
            get => _statusColor;
            set { _statusColor = value; OnPropertyChanged(); }
        }

        public int Progress
        {
            get => _progress;
            set { _progress = value; OnPropertyChanged(); }
        }

        public bool IsBusy
        {
            get => _isBusy;
            set { _isBusy = value; OnPropertyChanged(); }
        }

        public bool IsCurrentMirror
        {
            get => _isCurrentMirror;
            set { _isCurrentMirror = value; OnPropertyChanged(); }
        }

        // ── INPC ─────────────────────────────────────────────────────────────
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? propName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }
}

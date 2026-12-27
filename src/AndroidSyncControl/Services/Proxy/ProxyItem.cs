using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace AndroidSyncControl.Services.Proxy
{
    public class ProxyItem : INotifyPropertyChanged
    {
        private string _id = Guid.NewGuid().ToString("N");
        private string _host = string.Empty;
        private int _port = 8080;
        private string? _username;
        private string? _password;
        private ProxyType _type = ProxyType.Http;
        private ProxyStatus _status = ProxyStatus.Unknown;
        private string _statusColor = "#94A3B8";
        private int _latencyMs = -1;
        private string? _outgoingIp;
        private string? _assignedDeviceSerial;
        private int _localGatewayPort = 0;
        private DateTimeOffset _lastChecked = DateTimeOffset.MinValue;
        private bool _isSelected = false;

        public string Id
        {
            get => _id;
            set { _id = value; OnPropertyChanged(); }
        }

        public string Host
        {
            get => _host;
            set { _host = value; OnPropertyChanged(); OnPropertyChanged(nameof(FullAddress)); }
        }

        public int Port
        {
            get => _port;
            set { _port = value; OnPropertyChanged(); OnPropertyChanged(nameof(FullAddress)); }
        }

        public string? Username
        {
            get => _username;
            set { _username = value; OnPropertyChanged(); OnPropertyChanged(nameof(FullAddress)); }
        }

        public string? Password
        {
            get => _password;
            set { _password = value; OnPropertyChanged(); OnPropertyChanged(nameof(FullAddress)); }
        }

        public ProxyType Type
        {
            get => _type;
            set { _type = value; OnPropertyChanged(); }
        }

        public ProxyStatus Status
        {
            get => _status;
            set 
            { 
                _status = value; 
                OnPropertyChanged();
                StatusColor = value switch
                {
                    ProxyStatus.Live => "#10B981",     // Green
                    ProxyStatus.Dead => "#EF4444",     // Red
                    ProxyStatus.Checking => "#F59E0B", // Amber
                    _ => "#94A3B8"                     // Slate
                };
            }
        }

        public string StatusColor
        {
            get => _statusColor;
            private set { _statusColor = value; OnPropertyChanged(); }
        }

        public int LatencyMs
        {
            get => _latencyMs;
            set { _latencyMs = value; OnPropertyChanged(); OnPropertyChanged(nameof(LatencyDisplay)); }
        }

        public string LatencyDisplay => _latencyMs > 0 ? $"{_latencyMs} ms" : "---";

        public string? OutgoingIp
        {
            get => _outgoingIp;
            set { _outgoingIp = value; OnPropertyChanged(); }
        }

        public string? AssignedDeviceSerial
        {
            get => _assignedDeviceSerial;
            set 
            { 
                _assignedDeviceSerial = value; 
                OnPropertyChanged(); 
                OnPropertyChanged(nameof(IsAssigned));
                OnPropertyChanged(nameof(AssignedDeviceDisplay));
            }
        }

        public bool IsAssigned => !string.IsNullOrEmpty(_assignedDeviceSerial);
        public string AssignedDeviceDisplay => string.IsNullOrEmpty(_assignedDeviceSerial) ? "Chưa gán" : _assignedDeviceSerial;

        public int LocalGatewayPort
        {
            get => _localGatewayPort;
            set { _localGatewayPort = value; OnPropertyChanged(); OnPropertyChanged(nameof(GatewayDisplay)); }
        }

        public string GatewayDisplay => _localGatewayPort > 0 ? $"127.0.0.1:{_localGatewayPort}" : "---";

        public DateTimeOffset LastChecked
        {
            get => _lastChecked;
            set { _lastChecked = value; OnPropertyChanged(); }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set { _isSelected = value; OnPropertyChanged(); }
        }

        public string FullAddress
        {
            get
            {
                if (string.IsNullOrEmpty(_username))
                    return $"{Host}:{Port}";
                return $"{Host}:{Port}:{Username}:{Password}";
            }
        }

        public static ProxyItem? Parse(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;
            line = line.Trim();

            // Formats:
            // 1. host:port
            // 2. host:port:user:pass
            // 3. user:pass@host:port
            // 4. http://user:pass@host:port
            try
            {
                if (line.Contains("://"))
                {
                    var uri = new Uri(line);
                    var item = new ProxyItem
                    {
                        Host = uri.Host,
                        Port = uri.Port > 0 ? uri.Port : 8080,
                        Type = uri.Scheme.StartsWith("socks", StringComparison.OrdinalIgnoreCase) ? ProxyType.Socks5 : ProxyType.Http
                    };
                    if (!string.IsNullOrEmpty(uri.UserInfo))
                    {
                        var uParts = uri.UserInfo.Split(':');
                        item.Username = uParts[0];
                        if (uParts.Length > 1) item.Password = uParts[1];
                    }
                    return item;
                }

                if (line.Contains('@'))
                {
                    var atParts = line.Split('@');
                    var creds = atParts[0].Split(':');
                    var hostPort = atParts[1].Split(':');
                    return new ProxyItem
                    {
                        Host = hostPort[0].Trim(),
                        Port = int.Parse(hostPort[1].Trim()),
                        Username = creds[0].Trim(),
                        Password = creds.Length > 1 ? creds[1].Trim() : null
                    };
                }

                var parts = line.Split(new[] { ':', '\t', '|' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && int.TryParse(parts[1].Trim(), out int port))
                {
                    var item = new ProxyItem
                    {
                        Host = parts[0].Trim(),
                        Port = port
                    };
                    if (parts.Length >= 4)
                    {
                        item.Username = parts[2].Trim();
                        item.Password = parts[3].Trim();
                    }
                    return item;
                }
            }
            catch { }
            return null;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? propName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }

    public enum ProxyType
    {
        Http,
        Https,
        Socks5
    }

    public enum ProxyStatus
    {
        Unknown,
        Checking,
        Live,
        Dead
    }
}

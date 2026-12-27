using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AndroidSyncControl.DataClass
{
    public sealed class SettingData
    {
        public double ViewPercent { get; set; } = 30;
        public int MaxFps { get; set; } = 24;
        public int MaxSize { get; set; } = 0;
        public int Timeout { get; set; } = 5000;
        public bool UseGpu { get; set; } = true;
        public bool IsAudio { get; set; } = false;

        /// <summary>UI theme mode: "System" (follow OS), "Light" or "Dark".</summary>
        public string Theme { get; set; } = "System";

        /// <summary>UI language: "English" or "Vietnamese". Empty = follow the Windows display language on first run.</summary>
        public string Language { get; set; } = "";

        /// <summary>Automatically check for updates on startup.</summary>
        public bool AutoCheckUpdate { get; set; } = true;

        /// <summary>Manifest URL for checking updates. Defaults to GitHub releases raw manifest.</summary>
        public string UpdateManifestUrl { get; set; } = Infrastructure.AppPaths.DefaultManifestUrl;

        /// <summary>Base port for local proxy gateway (default 9000, e.g. 9000..9100)</summary>
        public int GatewayBasePort { get; set; } = 9000;

        /// <summary>Device polling interval in milliseconds (default 3000ms)</summary>
        public int DevicePollIntervalMs { get; set; } = 3000;

        /// <summary>Proxy periodic health check interval in minutes (default 5 min)</summary>
        public int ProxyCheckIntervalMinutes { get; set; } = 5;
    }
}

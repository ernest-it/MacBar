using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace MacBar
{
    public class PinnedApp
    {
        public string Target { get; set; }   // .lnk, .exe or shell:AppsFolder\<AUMID>
        public string Aumid { get; set; }
        public string ExePath { get; set; }
        public string Name { get; set; }
    }

    public class Settings
    {
        public string Theme { get; set; }          // Auto | Light | Dark
        public int Opacity { get; set; }           // 0-100 tint opacity for both bars
        public int Blur { get; set; }              // 0 none, 1 light, 2 strong
        public int IconSize { get; set; }          // dock icon size (DIP)
        public int DockMagnify { get; set; }       // hover magnification in percent (100 = off)
        public bool DockReservesSpace { get; set; }    // maximized windows stop above the dock (only when auto-hide is off)
        public int DockAutoHide { get; set; }          // 0 never, 1 always (macOS), 2 when a window overlaps (intellihide)
        public int SettingsVersion { get; set; }
        public bool MenuBarReservesSpace { get; set; } // maximized windows stop below the menu bar
        public bool ShowTrayIcons { get; set; }
        public bool ShowBatteryPercent { get; set; }
        public bool NowPlayingExpanded { get; set; }   // Now Playing island always shows the artist and controls (not just on hover)
        public bool HasLocation { get; set; }
        public string WeatherLocation { get; set; }
        public double Latitude { get; set; }
        public double Longitude { get; set; }
        public bool Fahrenheit { get; set; }
        public List<PinnedApp> Pinned { get; set; }
        public bool PinsImported { get; set; }
        public List<string> HiddenTrayIcons { get; set; } // TrayIcon.Key values the user chose to hide
        public bool ShowLighting { get; set; }      // OpenRGB profiles menu (shown only while OpenRGB's SDK server runs)
        public string OpenRgbProfile { get; set; }  // last profile loaded from MacBar
        public bool ZonesEnabled { get; set; }      // dragged windows land in the zone under the mouse
        public bool ZonesShiftOnly { get; set; }    // only while Shift is held (otherwise always, and Shift skips it)
        public bool ZonesWinArrows { get; set; }    // Win + arrow keys move the focused window between zones
        public int ZonesGap { get; set; }           // pixels between zones and around the screen edge
        // Remembers the taskbar's auto-hide state so it can be restored even after a crash.
        public bool TaskbarHidden { get; set; }
        public int SavedTaskbarState { get; set; }

        public Settings()
        {
            Theme = "Auto"; Opacity = 20; Blur = 1; IconSize = 44; DockMagnify = 140; DockAutoHide = 0;
            MenuBarReservesSpace = true; DockReservesSpace = true;
            ShowTrayIcons = true; ShowBatteryPercent = true; ShowLighting = true; OpenRgbProfile = "";
            ZonesEnabled = true; ZonesWinArrows = true; ZonesGap = 8;
            Fahrenheit = true; WeatherLocation = ""; Pinned = new List<PinnedApp>(); HiddenTrayIcons = new List<string>();
        }

        public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MacBar");
        static string FilePath { get { return Path.Combine(Dir, "settings.json"); } }

        public static Settings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var s = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(FilePath));
                    if (s != null)
                    {
                        if (s.Pinned == null) s.Pinned = new List<PinnedApp>();
                        if (s.HiddenTrayIcons == null) s.HiddenTrayIcons = new List<string>();
                        s.Opacity = Math.Max(0, Math.Min(100, s.Opacity));
                        s.Blur = Math.Max(0, Math.Min(2, s.Blur));
                        s.IconSize = Math.Max(28, Math.Min(80, s.IconSize));
                        s.DockAutoHide = Math.Max(0, Math.Min(2, s.DockAutoHide));
                        if (s.DockMagnify == 0) s.DockMagnify = 140; // settings saved before magnification existed
                        s.DockMagnify = Math.Max(100, Math.Min(200, s.DockMagnify));
                        s.ZonesGap = Math.Max(0, Math.Min(48, s.ZonesGap));
                        if (s.SettingsVersion < 2)
                        {
                            // v2: slightly smaller default icons, dock auto-hides by default.
                            if (s.IconSize == 48) s.IconSize = 44;
                            s.DockAutoHide = 1;
                            s.SettingsVersion = 2;
                            s.Save();
                        }
                        return s;
                    }
                }
            }
            catch { }
            return new Settings { SettingsVersion = 2 };
        }

        public void Save()
        {
            if (Demo.On) return; // demo mode never touches the real settings
            try
            {
                Directory.CreateDirectory(Dir);
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(this));
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
                else File.Move(tmp, FilePath);
            }
            catch { }
        }
    }
}

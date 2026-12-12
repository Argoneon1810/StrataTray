using Microsoft.Win32;

namespace StrataTray.Infra
{
    class StartupRegistry
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        readonly string executablePath;

        public StartupRegistry(string executablePath)
        {
            this.executablePath = executablePath ?? "";
        }

        public virtual bool IsEnabled
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey, false))
                    return k != null && k.GetValue("StrataTray") != null;
            }
        }

        public virtual void SetEnabled(bool enabled)
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                if (k == null) return;
                if (enabled) k.SetValue("StrataTray", "\"" + executablePath + "\"");
                else if (k.GetValue("StrataTray") != null) k.DeleteValue("StrataTray");
            }
        }
    }
}

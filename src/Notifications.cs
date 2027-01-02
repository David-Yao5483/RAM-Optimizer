using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows.Threading;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace RamOptimizer
{
    internal interface INotifications : IDisposable
    {
        bool Show(UiText ui, string title, string message, bool ask, Action<string> reply);
        void Clear();
    }

    // Windows calls this interface for actions taken from Notification Center.
    [ComVisible(true), Guid("53E31837-6600-4A81-9395-75CFFE746F94")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface INotificationActivationCallback
    {
        void Activate([MarshalAs(UnmanagedType.LPWStr)] string appId,
            [MarshalAs(UnmanagedType.LPWStr)] string arguments, IntPtr input, uint count);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
#if CHECKS
    [Guid("AA37855D-1964-40A9-8034-37B458599E0D")]
#else
    [Guid("D3020480-F4DA-437E-A305-551DE4724E01")]
#endif
    public sealed class NotificationActivator : INotificationActivationCallback
    {
        internal static event Action<string, string> Activated;

        public void Activate(string appId, string arguments, IntPtr input, uint count)
        {
            var handler = Activated;
            if (handler != null) handler(appId, arguments);
        }
    }

    internal sealed class Notifications : INotifications
    {
        private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        private readonly string appId;
        private readonly string registryPath;
        private readonly string iconPath;
        private string iconUri;
        private readonly RegistrationServices registration = new RegistrationServices();
        private int cookie;
        private ToastNotifier notifier;
        private ToastNotification current;
        private string token;
        private Action<string> onReply;
        private string displayName;

        internal Notifications(string id = "DavidYao.RAMOptimizer", string iconFolder = null)
        {
            appId = id;
            registryPath = @"Software\Classes\AppUserModelId\" + appId;
            iconPath = Path.Combine(iconFolder ?? Preferences.DefaultFolder, "notification.png");
        }

        private string PrepareIcon()
        {
            // The Windows shell reads the logo in a separate process. Publish the
            // embedded image once per session and keep it available after sending.
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(iconPath));
                using (var image = typeof(Notifications).Assembly.GetManifestResourceStream("notification.png"))
                using (var file = File.Create(iconPath)) image.CopyTo(file);
                return new Uri(iconPath).AbsoluteUri;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (SecurityException) { }
            return null; // A read-only profile must not prevent a notification.
        }

        private void Register(string name)
        {
            // Only a running instance can confirm an outstanding request. Do not
            // install a startup command or launch a new copy for an old toast.
            if (cookie == 0)
            {
                cookie = registration.RegisterTypeForComClients(typeof(NotificationActivator),
                    RegistrationClassContext.LocalServer, RegistrationConnectionType.MultipleUse);
                NotificationActivator.Activated += Activate;
            }
            if (displayName != name)
            {
                if (iconUri == null) iconUri = PrepareIcon();
                using (var key = Registry.CurrentUser.CreateSubKey(registryPath))
                {
                    key.SetValue("DisplayName", name);
                    if (iconUri != null) key.SetValue("IconUri", iconPath);
                    key.SetValue("CustomActivator", typeof(NotificationActivator).GUID.ToString("B"));
                }
                displayName = name;
            }
            if (notifier == null) notifier = ToastNotificationManager.CreateToastNotifier(appId);
        }

        internal static string Template(UiText ui, string title, string message, bool ask, string id, string logo)
        {
            string image = logo == null ? "" : "<image placement=\"appLogoOverride\" src=\"" +
                SecurityElement.Escape(logo) + "\"/>";
            string actions = ask ? "<actions><action content=\"" + SecurityElement.Escape(ui["ToastCancel"]) +
                "\" arguments=\"cancel:" + id + "\"/><action content=\"" + SecurityElement.Escape(ui["ToastYes"]) +
                "\" arguments=\"yes:" + id + "\"/></actions>" : "";
            return "<toast launch=\"open:" + id + "\"><visual><binding template=\"ToastGeneric\"><text>" +
                SecurityElement.Escape(title) + "</text><text>" + SecurityElement.Escape(message) +
                "</text>" + image + "</binding></visual>" + actions + "</toast>";
        }

        public bool Show(UiText ui, string title, string message, bool ask, Action<string> reply)
        {
            Clear();
            try
            {
                Register(ui["AppTitle"]);
                token = Guid.NewGuid().ToString("N");
                onReply = reply;
                var xml = new XmlDocument();
                xml.LoadXml(Template(ui, title, message, ask, token, iconUri));
                current = new ToastNotification(xml) { Tag = ask ? "auto" : "result" };
                current.Activated += ToastActivated;
                notifier.Show(current);
                return true;
            }
            catch (Exception e)
            {
                System.Diagnostics.Trace.WriteLine(e);
                Clear();
                return false;
            }
        }

        private void ToastActivated(ToastNotification sender, object args)
        {
            var activation = args as ToastActivatedEventArgs;
            if (activation != null) Activate(appId, activation.Arguments);
        }

        private void Activate(string id, string arguments)
        {
            if (id != appId || dispatcher.HasShutdownStarted) return;
            dispatcher.BeginInvoke(new Action(() => {
                // Both the banner and COM can report the same click. Consume once.
                if (token == null) return;
                string action = arguments == "yes:" + token ? "yes" : arguments == "cancel:" + token ? "cancel" :
                    arguments == "open:" + token ? "open" : null;
                if (action == null) return;
                var reply = onReply;
                Clear();
                reply(action);
            }));
        }

        public void Clear()
        {
            token = null;
            onReply = null;
            var toast = current;
            current = null;
            if (toast == null) return;
            try
            {
                toast.Activated -= ToastActivated;
                notifier.Hide(toast);
            }
            catch (Exception e) { System.Diagnostics.Trace.WriteLine(e); }
        }

        public void Dispose()
        {
            Clear();
            if (cookie == 0) return;
            NotificationActivator.Activated -= Activate;
            try { registration.UnregisterTypeForComClients(cookie); }
            catch (COMException e) { System.Diagnostics.Trace.WriteLine(e); }
            cookie = 0;
            if (displayName == null) return;
            try { Registry.CurrentUser.DeleteSubKey(registryPath, false); }
            catch (Exception e) { System.Diagnostics.Trace.WriteLine(e); }
        }
    }
}

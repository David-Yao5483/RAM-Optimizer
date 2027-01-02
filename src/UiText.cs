using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Windows;
using System.Windows.Data;

namespace RamOptimizer
{
    internal sealed class PillRadius : IValueConverter
    {
        public object Convert(object value, Type type, object parameter, CultureInfo culture)
        {
            return new CornerRadius((double)value / 2);
        }
        public object ConvertBack(object value, Type type, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }

    internal sealed class UiText
    {
        internal static readonly string[] Choices = { "system", "zh-CN", "en-US" };
        private static readonly Dictionary<string, string[]> catalog = Load();
        private readonly int column;

        private static Dictionary<string, string[]> Load()
        {
            var entries = new Dictionary<string, string[]>();
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Strings.txt"))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    var pair = line.Split('|');
                    if (pair.Length != 3 || String.IsNullOrWhiteSpace(pair[1]) || String.IsNullOrWhiteSpace(pair[2]))
                        throw new InvalidDataException(line);
                    entries.Add(pair[0], pair);
                }
            }
            return entries;
        }

        internal UiText(string choice, CultureInfo displayLanguage = null)
        {
            var system = displayLanguage ?? CultureInfo.CurrentUICulture;
            bool chinese = choice == "zh-CN" || (choice != "en-US" && system.TwoLetterISOLanguageName == "zh");
            column = chinese ? 1 : 2;
        }

        internal string this[string key] { get { return catalog[key][column]; } }
        internal string Format(string key, params object[] arguments)
        {
            return String.Format(CultureInfo.CurrentCulture, this[key], arguments);
        }
        internal void Apply(Window window)
        {
            window.Language = System.Windows.Markup.XmlLanguage.GetLanguage(Choices[column]);
            foreach (var key in catalog.Keys) window.Resources[key] = this[key];
        }
    }

    // Store the outcome, not translated sentences, so history follows the display language.
    [DataContract]
    internal sealed class RunReport
    {
        [DataMember] internal string Time;
        [DataMember] internal int Mode;
        [DataMember] internal int? Error;
        [DataMember] internal long Before, After;
        [DataMember] internal int Requested, Succeeded;
        [DataMember] internal bool Self;
        [DataMember] internal int Background = -1, Failed;
        [DataMember] internal bool SmartRun, ScanFailed;
        [DataMember] internal int Skipped, Rebounded, Level;
        [DataMember] internal double Seconds;

        internal string Title(UiText ui)
        {
            return ui[!Error.HasValue ? "ResultTitle" : Error == 1223 ? "Canceled" : "Failure"];
        }
        internal bool Incomplete
        {
            get
            {
                // Deep mode runs only system actions and never trims the app itself.
                return Error.HasValue || (Mode != 2 && !Self) || ScanFailed || Failed > 0 ||
                    (Requested & ~Succeeded) != 0;
            }
        }
        internal string NotificationTitle(UiText ui)
        {
            if (Error.HasValue) return Title(ui);
            if (Incomplete)
                return ui[Self || Background > 0 || Succeeded != 0 ? "PartialResult" : "Failure"];
            return ui[Mode == 1 ? "GamingDone" : Mode == 2 ? "DeepDone" : "SmartDone"];
        }
        internal string Details(UiText ui)
        {
            if (Error.HasValue)
                return Error == 1223 ? ui["CanceledHelp"] : ui.Format("FailureHelp", Error.Value);
            var lines = new List<string>();
            if (Mode != 2)
            {
                lines.Add(ui[Self ? "DoneSelf" : "FailedSelf"]);
                if (SmartRun)
                {
                    if (Background >= 0) lines.Add(ui.Format("SmartCount", Background, Skipped, Failed));
                    if (ScanFailed) lines.Add(ui["ScanFailed"]);
                    if (Rebounded > 0) lines.Add(ui.Format("Rebounded", Rebounded));
                }
                else
                {
                    if (Background >= 0) lines.Add(ui.Format("BackgroundCount", Background));
                    if (Failed > 0) lines.Add(ui.Format("FailedCount", Failed));
                }
            }
            foreach (bool success in new[] { true, false })
            {
                int mask = Requested & (success ? Succeeded : ~Succeeded);
                if (mask == 0) continue;
                lines.Add(ui[success ? "StepDone" : "StepFailed"]);
                for (int i = 0; i < Memory.Steps.Length; i++)
                    if ((mask & (int)Memory.Steps[i]) != 0) lines.Add("• " + ui["Step" + i]);
            }
            return String.Join("\n", lines);
        }
        internal string Amounts
        {
            get { return (Before / 1048576.0).ToString("N0") + " MB  →  " + (After / 1048576.0).ToString("N0") + " MB"; }
        }
        internal string Serialize()
        {
            using (var stream = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(RunReport)).WriteObject(stream, this);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }
        internal static string History(string entry, UiText ui)
        {
            if (!entry.StartsWith("{", StringComparison.Ordinal)) return entry;
            try
            {
                using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(entry)))
                {
                    var data = (RunReport)new DataContractJsonSerializer(typeof(RunReport)).ReadObject(stream);
                    if (data == null || data.Mode < 0 || data.Mode > 3 || String.IsNullOrEmpty(data.Time)) return entry;
                    string mode = data.Mode == 3 ? ui["AutoLabel"] : ui.Format("ModeTitle", ui["Mode" + data.Mode]);
                    string info = data.Error.HasValue ? data.Title(ui) : ui.Format("Change", Snapshot.Delta(data.After - data.Before)) + "\n" + data.Amounts;
                    if (data.SmartRun && data.Level >= 0 && data.Level <= 2)
                        mode += " · " + ui["Level" + data.Level];
                    return ui.Format("HistoryHeading", data.Time, mode) + "\n" + info + "\n" + data.Details(ui)
                        + (data.Seconds > 0 ? "\n" + ui.Format("Elapsed", data.Seconds.ToString("0.0")) : "");
                }
            }
            catch (SerializationException) { return entry; }
        }
    }
}

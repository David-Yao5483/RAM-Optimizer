using System;
using System.IO;
using System.Collections.Generic;
using System.Text;

namespace RamOptimizer
{
    internal sealed class Preferences
    {
        internal int Mode, Threshold = 85;
        internal bool Auto, Background = true, GameLow = true;
        internal ActionSet Deep = ActionSet.Deep;
        internal string Excluded = "";
        internal string Language = "system";
        internal readonly List<string> Records = new List<string>();
        private readonly string folder;

        public Preferences(string path)
        {
            folder = path;
            if (path == null) return;
            try
            {
                var file = Path.Combine(path, "preferences.txt");
                if (File.Exists(file))
                {
                    string[] data = File.ReadAllLines(file);
                    int n;
                    if (data.Length >= 7)
                    {
                        if (int.TryParse(data[0], out n) && n >= 0 && n <= 2) Mode = n;
                        if (int.TryParse(data[1], out n) && n >= 60 && n <= 95) Threshold = n;
                        Auto = data[2] == "True";
                        Background = data[3] != "False";
                        GameLow = data[4] != "False";
                        if (int.TryParse(data[5], out n) && Memory.Valid((ActionSet)n)) Deep = (ActionSet)n;
                        Excluded = data[6];
                        if (data.Length > 7 && Array.IndexOf(UiText.Choices, data[7]) >= 0) Language = data[7];
                    }
                }
                var history = Path.Combine(path, "history.txt");
                if (File.Exists(history))
                    foreach (var line in File.ReadLines(history))
                    {
                        if (Records.Count == 30) break;
                        if (line.Length < 1024) Records.Add(line.Replace("|", "\n"));
                    }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Record(string text)
        {
            Records.Insert(0, text.Replace("\r", ""));
            if (Records.Count > 30) Records.RemoveAt(30);
        }

        public bool Save()
        {
            if (folder == null) return true;
            try
            {
                Directory.CreateDirectory(folder);
                File.WriteAllLines(Path.Combine(folder, "preferences.txt"), new string[] {
                    Mode.ToString(), Threshold.ToString(), Auto.ToString(), Background.ToString(), GameLow.ToString(),
                    ((int)Deep).ToString(), Excluded.Replace("\r", "").Replace("\n", ","), Language }, Encoding.UTF8);
                File.WriteAllLines(Path.Combine(folder, "history.txt"),
                    Records.ConvertAll(x => x.Replace("\n", "|")), Encoding.UTF8);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}

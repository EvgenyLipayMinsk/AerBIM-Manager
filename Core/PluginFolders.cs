using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace AerBIM.Manager.Core
{
    /// <summary>Папки плагина и перенос настроек из папки с прежним названием проекта.</summary>
    internal static class PluginFolders
    {
        private const string IndexName = "profiles.json";

        private static readonly string Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AerBIM");

        /// <summary>%AppData%\AerBIM\AerBIM Manager: профили настроек и журналы.</summary>
        public static string Settings { get; } = Path.Combine(Root, "AerBIM Manager");

        /// <summary>
        /// Однократно копирует настройки из прежней папки. Старая папка остаётся: ею пользуется
        /// ранее установленная версия. Существующие файлы новой папки не перезаписываются.
        /// </summary>
        public static void MigrateLegacy()
        {
            try
            {
                // Журнал пишется после копирования: иначе новый файл за сегодня закроет перенос старого.
                List<string> failures = Migrate(Path.Combine(Root, "PluginForRevit"), Settings);
                foreach (string failure in failures) PluginLog.Warn("settings.migrate", failure);
            }
            catch (Exception ex)
            {
                PluginLog.Error("settings.migrate", ex);
            }
        }

        private static List<string> Migrate(string source, string target)
        {
            var failures = new List<string>();
            string index = Path.Combine(target, IndexName);
            // profiles.json в новой папке — признак завершённого переноса.
            if (File.Exists(index) || !Directory.Exists(source)) return failures;

            source = Path.GetFullPath(source) + Path.DirectorySeparatorChar;
            string oldIndex = source + IndexName;
            bool complete = true;
            foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                string relative = file.Substring(source.Length);
                if (string.Equals(relative, IndexName, StringComparison.OrdinalIgnoreCase)) continue;
                string copy = Path.Combine(target, relative);
                if (File.Exists(copy)) continue;
                try
                {
                    CopyFile(file, copy);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    failures.Add($"Не скопирован файл «{file}»: {ex.Message}");
                    // Занятый журнал не мешает перенести профили.
                    bool isLog = relative.StartsWith("logs" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(relative, "mcp.log", StringComparison.OrdinalIgnoreCase);
                    if (!isLog) complete = false;
                }
            }

            // Без всех профилей список не записываем: перенос повторится при следующем запуске.
            if (complete && File.Exists(oldIndex)) WriteIndex(oldIndex, index, source, target);
            return failures;
        }

        private static void WriteIndex(string oldIndex, string index, string source, string target)
        {
            var serializer = new JavaScriptSerializer();
            List<ProfileEntry> profiles = serializer.Deserialize<List<ProfileEntry>>(File.ReadAllText(oldIndex)) ?? new List<ProfileEntry>();
            foreach (ProfileEntry profile in profiles)
            {
                if (string.IsNullOrWhiteSpace(profile?.FilePath)) continue;
                string path = Path.GetFullPath(profile.FilePath);
                if (path.StartsWith(source, StringComparison.OrdinalIgnoreCase))
                    profile.FilePath = Path.Combine(target, path.Substring(source.Length));
            }
            Directory.CreateDirectory(target);
            string temporary = index + ".tmp";
            File.WriteAllText(temporary, serializer.Serialize(profiles));
            File.Move(temporary, index);
        }

        /// <summary>Копия через временный файл: прерванный перенос не оставит обрезанный профиль.</summary>
        private static void CopyFile(string file, string copy)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(copy));
            string temporary = copy + ".tmp";
            File.Copy(file, temporary, true);
            File.Move(temporary, copy);
        }
    }
}

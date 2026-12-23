using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AerBIM.Manager.Core.Clashes
{
    /// <summary>Где лежат результаты и отметки модели.</summary>
    internal sealed class ClashLocation
    {
        /// <summary>База модели (&lt;модель&gt;.json): Source коллизий, рядом с ней отметки и результаты.</summary>
        public string Store = "";
        /// <summary>Прежнее место в профиле пользователя.</summary>
        public string ProfileStore = "";
        /// <summary>Общая папка отчётов Navisworks; null — общей папки нет.</summary>
        public string NavisFolder;
        public bool Shared;
        /// <summary>Почему отметки видны только этому пользователю.</summary>
        public string Reason = "";
    }

    /// <summary>
    /// Общая папка «AerBIM Manager Коллизии» рядом с файлом-хранилищем (или с файлом модели без совместной работы).
    /// Путь у каждого вычисляется от своего пути к модели, внутри файлов — только относительные пути.
    /// Без Revit API: путь к модели передаётся строкой.
    /// </summary>
    internal static class ClashFolder
    {
        public const string Name = "AerBIM Manager Коллизии";
        public const string ModelFolder = "Модель";
        public const string NavisFolderName = "Navisworks";
        private const int NameLimit = 100;

        /// <summary>Диск или UNC. Revit Server (RSN://), облако и заголовок несохранённой модели — не файловый путь.</summary>
        public static bool IsFilePath(string path) =>
            !string.IsNullOrEmpty(path) && !path.Contains("://") && Regex.IsMatch(path, @"^([A-Za-z]:[\\/]|\\\\[^\\?]+\\[^\\]+\\)");

        public static string RootFor(string modelFile) => Path.Combine(Path.GetDirectoryName(modelFile), Name);

        /// <summary>Имя без хеша пути: у одного пользователя диск подключён буквой, у другого UNC.</summary>
        public static string SharedStore(string modelFile)
        {
            string name = Path.GetFileName(modelFile);
            if (name.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
            name = ModelClashStore.SafeName(name);
            if (name.Length > NameLimit) name = name.Substring(0, NameLimit);
            return Path.Combine(RootFor(modelFile), ModelFolder, name + ".json");
        }

        public static string NavisFolderFor(string modelFile) => Path.Combine(RootFor(modelFile), NavisFolderName);

        /// <summary>База принадлежит этой модели: общая или из профиля.</summary>
        public static bool IsStoreOf(string modelPath, string store, string profileFolder = null) =>
            string.Equals(store, ModelClashStore.PathFor(modelPath, profileFolder), StringComparison.OrdinalIgnoreCase) ||
            (IsFilePath(modelPath) && string.Equals(store, SharedStore(modelPath), StringComparison.OrdinalIgnoreCase));

        /// <summary>Выбирает место хранения. Обращается к диску модели: вызывать не из потока окна.</summary>
        /// <param name="modelPath">Идентификатор модели: путь хранилища, файла или заголовок (как для профиля).</param>
        /// <param name="sharedSource">Файл, рядом с которым нужна общая папка; null — его нет.</param>
        /// <param name="noShareReason">Почему файла нет.</param>
        public static ClashLocation Resolve(string modelPath, string sharedSource, string noShareReason, string profileFolder = null)
        {
            var location = new ClashLocation { ProfileStore = ModelClashStore.PathFor(modelPath, profileFolder) };
            location.Store = location.ProfileStore;
            if (string.IsNullOrEmpty(sharedSource)) location.Reason = noShareReason ?? "у модели нет файлового пути";
            else if (!IsFilePath(sharedSource)) location.Reason = "модель в облаке или на Revit Server, у неё нет папки в сети";
            else
            {
                location.Reason = Unavailable(sharedSource);
                if (location.Reason.Length == 0)
                {
                    location.Shared = true;
                    location.Store = SharedStore(sharedSource);
                    location.NavisFolder = NavisFolderFor(sharedSource);
                }
            }
            return location;
        }

        private static string Unavailable(string modelFile)
        {
            string parent = Path.GetDirectoryName(modelFile);
            try
            {
                if (!Directory.Exists(parent)) return $"папка модели недоступна ({parent})";
                // Проверяется самая глубокая из существующих: права на общую папку могут отличаться.
                string root = RootFor(modelFile);
                string folder = new[] { Path.Combine(root, ModelFolder), root, parent }.First(Directory.Exists);
                using (new FileStream(Path.Combine(folder, $".aerbim-{Guid.NewGuid():N}.probe"), FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
                return "";
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                PluginLog.Warn("clash.folder", $"{parent}: {ex.Message}");
                return "в папку модели нельзя записать: " + ex.Message;
            }
        }

        /// <summary>
        /// Создаёт папку файла перед записью. Саму папку модели не воссоздаёт: если она пропала (переименована,
        /// диск отключён), запись должна закончиться ошибкой, а не уйти в новое место.
        /// </summary>
        public static void EnsureFolder(string file)
        {
            string folder = Path.GetDirectoryName(file);
            if (Directory.Exists(folder)) return;
            for (string up = folder; !string.IsNullOrEmpty(up); up = Path.GetDirectoryName(up))
            {
                if (!string.Equals(Path.GetFileName(up), Name, StringComparison.OrdinalIgnoreCase)) continue;
                string parent = Path.GetDirectoryName(up);
                if (!Directory.Exists(parent)) throw new DirectoryNotFoundException($"Папка модели недоступна: {parent}");
                break;
            }
            Directory.CreateDirectory(folder);
        }

        public static bool IsInside(string file, string folder) =>
            Path.GetFullPath(file).StartsWith(Path.GetFullPath(folder).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Копирует отчёт и его картинки в свою подпапку общей папки Navisworks и переносит отметки.
        /// Такой же отчёт там уже есть — возвращается он. Копия собирается во временной папке и переименовывается целиком.
        /// </summary>
        public static string ImportReport(string report, string navisFolder, DateTime now)
        {
            report = Path.GetFullPath(report);
            string source = Path.GetDirectoryName(report), name = Path.GetFileName(report);
            // Только ссылки внутри папки отчёта; первым — сам отчёт.
            var files = new List<string> { name };
            files.AddRange(NavisReportReader.Read(new[] { report }).Items.Select(item => item.ImagePath)
                .Where(image => image != null && IsInside(image, source))
                .Select(image => Path.GetFullPath(image).Substring(source.TrimEnd('\\').Length + 1))
                .Distinct(StringComparer.OrdinalIgnoreCase));

            string stem = Path.GetFileNameWithoutExtension(report);
            Directory.CreateDirectory(navisFolder);
            string same = Directory.GetDirectories(navisFolder, stem + "*")
                .FirstOrDefault(folder => files.All(file => SameContent(Path.Combine(source, file), Path.Combine(folder, file))));
            if (same != null)
            {
                string existing = Path.Combine(same, name);
                ClashStatusStore.Transfer(report, existing);
                return existing;
            }

            string temporary = Path.Combine(navisFolder, ".aerbim-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (string file in files)
                {
                    string target = Path.Combine(temporary, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    File.Copy(Path.Combine(source, file), target);
                }
                ClashStatusStore.Transfer(report, Path.Combine(temporary, name));
                string final = Path.Combine(navisFolder, stem);
                for (int number = 1; ; number++)
                {
                    if (!Directory.Exists(final) && !File.Exists(final))
                    {
                        try
                        {
                            Directory.Move(temporary, final);
                            return Path.Combine(final, name);
                        }
                        catch (IOException) when (Directory.Exists(final) && number < 100) { } // имя успел занять коллега
                    }
                    final = Path.Combine(navisFolder, $"{stem} {now:yyyy-MM-dd}" + (number == 1 ? "" : $" ({number})"));
                }
            }
            finally
            {
                if (Directory.Exists(temporary)) DeleteTemporary(temporary);
            }
        }

        private static bool SameContent(string a, string b) =>
            File.Exists(b) && new FileInfo(a).Length == new FileInfo(b).Length && File.ReadAllBytes(a).SequenceEqual(File.ReadAllBytes(b));

        private static void DeleteTemporary(string folder)
        {
            try { Directory.Delete(folder, true); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                PluginLog.Warn("clash.folder.cleanup", $"Временная папка «{folder}» не удалена: {ex.Message}");
            }
        }
    }
}

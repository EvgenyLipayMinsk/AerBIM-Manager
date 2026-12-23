using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace AerBIM.Manager.Core.Clashes
{
    /// <summary>В файле уже есть отметка другого пользователя, которой мы не видели.</summary>
    internal sealed class ClashConflictException : Exception
    {
        public ClashStatus Status;
        public string Comment, By, At;

        public ClashConflictException(ClashStatus status, string comment, string by, string at)
            : base($"{by} в {ClashStatusStore.ShortTime(at)}: {ClashStatusText.Of(status)}" +
                  (string.IsNullOrEmpty(comment) ? "" : $" — «{comment}»") + ".")
        {
            Status = status; Comment = comment; By = by; At = at;
        }
    }

    /// <summary>
    /// Статусы и комментарии коллизий. Хранятся рядом с отчётом («отчёт.html.aerbim.json»), чтобы коллеги,
    /// открывшие тот же отчёт, видели отметки; если папка только для чтения — в профиле пользователя.
    /// Сохраняется только изменённая коллизия: файл перечитывается и в него вносится одна запись,
    /// поэтому отметки коллег, сделанные после открытия отчёта, не стираются.
    /// </summary>
    internal static class ClashStatusStore
    {
        private sealed class Entry
        {
            public string Status { get; set; }
            public string Comment { get; set; }
            public string By { get; set; }
            public string At { get; set; }
            public string Screenshot { get; set; }
            public string ScreenshotAt { get; set; }
        }

        public static string SidecarOf(string report) => report + ".aerbim.json";

        private static string FallbackOf(string report)
        {
            string hash;
            using (var sha = SHA1.Create())
            {
                hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(report.ToLowerInvariant()))).Replace("-", "").Substring(0, 16);
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AerBIM", "clashes", hash + ".json");
        }

        /// <summary>Подставляет сохранённые статусы: из файла рядом с отчётом и из профиля (новее — главнее).</summary>
        public static void Load(ClashReport report)
        {
            foreach (string file in report.Files)
            {
                var saved = new Dictionary<string, Entry>();
                var images = new Dictionary<string, Entry>();
                foreach (string path in new[] { SidecarOf(file), FallbackOf(file) })
                {
                    Dictionary<string, Entry> part = Read(path, out string error);
                    if (error != null) report.Warnings.Add($"Статусы «{Path.GetFileName(path)}» не прочитаны: {error}");
                    if (part == null) continue;
                    foreach (var pair in part)
                    {
                        if (!saved.TryGetValue(pair.Key, out Entry have) || string.CompareOrdinal(pair.Value.At ?? "", have.At ?? "") > 0) saved[pair.Key] = pair.Value;
                        if (!string.IsNullOrEmpty(pair.Value.ScreenshotAt) &&
                            (!images.TryGetValue(pair.Key, out Entry image) || string.CompareOrdinal(pair.Value.ScreenshotAt, image.ScreenshotAt) > 0))
                            images[pair.Key] = new Entry { Screenshot = ResolveScreenshot(path, pair.Value.Screenshot), ScreenshotAt = pair.Value.ScreenshotAt };
                    }
                }
                foreach (ClashItem item in report.Items.Where(i => i.Source == file))
                {
                    if (!saved.TryGetValue(item.Key, out Entry e)) continue;
                    item.Status = Enum.TryParse(e.Status, out ClashStatus s) ? s : ClashStatus.New;
                    item.Comment = e.Comment ?? "";
                    item.ChangedBy = e.By ?? "";
                    item.ChangedAt = e.At ?? "";
                    if (images.TryGetValue(item.Key, out Entry image))
                    {
                        item.ScreenshotPath = image.Screenshot;
                        item.ScreenshotAt = image.ScreenshotAt;
                    }
                }
            }
        }

        /// <summary>«12:40», а не сегодняшнее — «23.12 12:40».</summary>
        public static string ShortTime(string at)
        {
            if (!DateTime.TryParse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime time))
                return at ?? "";
            return time.ToString(time.Date == DateTime.Today ? "HH:mm" : "dd.MM HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>Отметка изменения файлов статусов (время и размер) для опроса.</summary>
        public static string Stamp(IEnumerable<string> reports) => string.Join("|", reports.SelectMany(report =>
            new[] { SidecarOf(report), FallbackOf(report) }).Select(path =>
        {
            var file = new FileInfo(path);
            return file.Exists ? file.LastWriteTimeUtc.Ticks + ":" + file.Length : "-";
        }));

        /// <summary>
        /// Сохраняет отметку одной коллизии. Возвращает путь файла статусов.
        /// expectedAt — время отметки, которую видел пользователь: если в файле более новая чужая,
        /// она не затирается (<see cref="ClashConflictException"/>). null — без проверки.
        /// </summary>
        public static string Save(ClashItem item, string expectedAt = null) => Save(item, false, null, expectedAt);

        // null удаляет только пользовательский скриншот, возвращая исходную картинку отчёта.
        public static string SetScreenshot(ClashItem item, byte[] png) => Save(item, true, png, null);

        private static string Save(ClashItem item, bool updateScreenshot, byte[] png, string expectedAt)
        {
            string sidecar = SidecarOf(item.Source);
            // Общая папка модели создаётся при первой записи. Место уже выбрано, поэтому без ухода в профиль.
            if (item.FromModel) ClashFolder.EnsureFolder(sidecar);
            try
            {
                Merge(sidecar, item, updateScreenshot, png, expectedAt);
                return sidecar;
            }
            catch (Exception ex) when (!item.FromModel && Directory.Exists(Path.GetDirectoryName(sidecar)) &&
                (ex is UnauthorizedAccessException || (ex is IOException && !File.Exists(sidecar) && !CanWrite(Path.GetDirectoryName(sidecar)))))
            {
                // Папка отчёта только для чтения — в профиль. Пропавшая папка — ошибка.
                string fallback = FallbackOf(item.Source);
                Directory.CreateDirectory(Path.GetDirectoryName(fallback));
                Merge(fallback, item, updateScreenshot, png, expectedAt);
                return fallback;
            }
        }

        /// <summary>
        /// Переносит отметки и скриншоты одной базы в другую: более новые главнее, исходные файлы не меняются.
        /// </summary>
        public static void Transfer(string fromReport, string toReport)
        {
            var source = new Dictionary<string, Entry>();
            foreach (string path in new[] { SidecarOf(fromReport), FallbackOf(fromReport) })
            {
                Dictionary<string, Entry> part = Read(path, out string error);
                if (error != null) throw new InvalidDataException($"Статусы «{Path.GetFileName(path)}» не прочитаны: {error}");
                if (part == null) continue;
                foreach (var pair in part)
                {
                    pair.Value.Screenshot = ResolveScreenshot(path, pair.Value.Screenshot);
                    if (!source.TryGetValue(pair.Key, out Entry have)) source[pair.Key] = pair.Value;
                    else Newer(have, pair.Value);
                }
            }
            if (source.Count == 0) return;
            string target = SidecarOf(toReport);
            ClashFolder.EnsureFolder(target);
            Update(target, data =>
            {
                bool changed = false;
                foreach (var pair in source)
                {
                    if (!data.TryGetValue(pair.Key, out Entry have)) data[pair.Key] = have = new Entry();
                    var incoming = new Entry
                    {
                        Status = pair.Value.Status, Comment = pair.Value.Comment, By = pair.Value.By, At = pair.Value.At,
                        Screenshot = pair.Value.Screenshot, ScreenshotAt = pair.Value.ScreenshotAt,
                    };
                    if (!string.IsNullOrEmpty(incoming.Screenshot))
                    {
                        // Картинка пропала — отметка переносится без неё.
                        if (!File.Exists(incoming.Screenshot)) incoming.ScreenshotAt = null;
                        else if (string.CompareOrdinal(incoming.ScreenshotAt ?? "", have.ScreenshotAt ?? "") > 0)
                        {
                            string folder = target + ".images", copy = Path.Combine(folder, Path.GetFileName(incoming.Screenshot));
                            Directory.CreateDirectory(folder);
                            if (!File.Exists(copy)) File.Copy(incoming.Screenshot, copy);
                            incoming.Screenshot = StoreScreenshot(target, copy);
                        }
                    }
                    changed |= Newer(have, incoming);
                }
                return changed;
            });
        }

        private static bool Newer(Entry have, Entry other)
        {
            bool changed = false;
            if (have.Status == null || string.CompareOrdinal(other.At ?? "", have.At ?? "") > 0)
            {
                have.Status = other.Status; have.Comment = other.Comment; have.By = other.By; have.At = other.At;
                changed = true;
            }
            if (string.CompareOrdinal(other.ScreenshotAt ?? "", have.ScreenshotAt ?? "") > 0)
            {
                have.Screenshot = other.Screenshot; have.ScreenshotAt = other.ScreenshotAt;
                changed = true;
            }
            return changed;
        }

        /// <summary>Перечитать файл (с повтором, если он на мгновение занят коллегой), изменить, записать.</summary>
        private static void Update(string path, Func<Dictionary<string, Entry>, bool> edit)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    bool newFile = !File.Exists(path);
                    using (var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    {
                        Dictionary<string, Entry> data = ReadData(stream, path, newFile);
                        if (!edit(data)) return;
                        byte[] bytes = new UTF8Encoding(false).GetBytes(new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(data));
                        string pending = path + ".pending";
                        // Основной файл остаётся блокировкой для старых и новых версий плагина.
                        DiagnosticFiles.WriteAtomic(pending, bytes, overwrite: true);
                        stream.Position = 0;
                        stream.SetLength(0);
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush(true);
                        DiagnosticFiles.DeleteTemporary(pending);
                    }
                    return;
                }
                catch (IOException) when (attempt < 10 && File.Exists(path))
                {
                    Thread.Sleep(150); // файл занят коллегой — подождать и повторить
                }
            }
        }

        private static void Merge(string path, ClashItem item, bool updateScreenshot, byte[] png, string expectedAt)
        {
            Entry entry = null;
            string screenshot = null, screenshotAt = null;
            Update(path, data =>
            {
                data.TryGetValue(item.Key, out Entry previous);
                // Проверка внутри той же блокировки, что и запись.
                if (expectedAt != null && previous != null && string.CompareOrdinal(previous.At ?? "", expectedAt) > 0 &&
                    !string.Equals(previous.By, item.ChangedBy, StringComparison.OrdinalIgnoreCase))
                    throw new ClashConflictException(Enum.TryParse(previous.Status, out ClashStatus theirs) ? theirs : ClashStatus.New,
                        previous.Comment ?? "", previous.By ?? "", previous.At);
                screenshot = item.ScreenshotPath;
                screenshotAt = item.ScreenshotAt;
                if (previous != null && string.CompareOrdinal(previous.ScreenshotAt ?? "", screenshotAt ?? "") > 0)
                {
                    screenshot = ResolveScreenshot(path, previous.Screenshot);
                    screenshotAt = previous.ScreenshotAt;
                }
                if (updateScreenshot)
                {
                    screenshot = null;
                    if (png != null)
                    {
                        string folder = path + ".images";
                        Directory.CreateDirectory(folder);
                        screenshot = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".png");
                        File.WriteAllBytes(screenshot, png);
                    }
                    // Версия остаётся и при удалении: старый локальный скрин не должен воскреснуть.
                    screenshotAt = DateTime.UtcNow.ToString("o");
                }
                bool keepStatus = updateScreenshot && previous != null && string.CompareOrdinal(previous.At ?? "", item.ChangedAt ?? "") > 0;
                // Сброс в «Не рассмотрено» тоже запись: коллега должен его увидеть, а перенос — не воскресить старую.
                entry = new Entry
                {
                    Status = keepStatus ? previous.Status : item.Status.ToString(),
                    Comment = keepStatus ? previous.Comment : item.Comment,
                    By = keepStatus ? previous.By : item.ChangedBy, At = keepStatus ? previous.At : item.ChangedAt,
                    Screenshot = StoreScreenshot(path, screenshot), ScreenshotAt = screenshotAt,
                };
                data[item.Key] = entry;
                return true;
            });
            item.ScreenshotPath = screenshot;
            item.ScreenshotAt = screenshotAt;
            if (updateScreenshot)
            {
                item.Status = Enum.TryParse(entry.Status, out ClashStatus savedStatus) ? savedStatus : ClashStatus.New;
                item.Comment = entry.Comment ?? "";
                item.ChangedBy = entry.By ?? "";
                item.ChangedAt = entry.At ?? "";
            }
        }

        private static string ResolveScreenshot(string statusPath, string image)
        {
            if (string.IsNullOrEmpty(image)) return null;
            return Path.GetFullPath(Path.IsPathRooted(image) ? image : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(statusPath)), image));
        }

        private static string StoreScreenshot(string statusPath, string image)
        {
            if (string.IsNullOrEmpty(image)) return null;
            string folder = Path.GetDirectoryName(Path.GetFullPath(statusPath)) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(image);
            return full.StartsWith(folder, StringComparison.OrdinalIgnoreCase) ? full.Substring(folder.Length) : full;
        }

        private static bool CanWrite(string folder)
        {
            try
            {
                string probe = Path.Combine(folder, ".aerbim-write-test");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return true;
            }
            catch (Exception) { return false; }
        }

        private static Dictionary<string, Entry> ReadData(Stream stream, string path, bool allowEmpty)
        {
            string text;
            using (var reader = new StreamReader(stream, Encoding.UTF8, true, 4096, leaveOpen: true))
                text = reader.ReadToEnd();
            var data = TryDeserialize(text);
            if (data != null) return data;

            string pending = path + ".pending";
            if (File.Exists(pending))
            {
                data = TryDeserialize(File.ReadAllText(pending, Encoding.UTF8));
                if (data != null) return data;
            }
            if (allowEmpty && string.IsNullOrWhiteSpace(text)) return new Dictionary<string, Entry>();
            throw new InvalidDataException($"Файл статусов «{path}» повреждён, пригодная резервная копия отсутствует.");
        }

        private static Dictionary<string, Entry> TryDeserialize(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            // Укороченный или некорректный JSON нельзя интерпретировать как отсутствие отметок.
            try { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, Entry>>(text); }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException) { return null; }
        }

        private static Dictionary<string, Entry> Read(string path, out string error)
        {
            error = null;
            if (!File.Exists(path)) return null;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        return ReadData(stream, path, allowEmpty: false);
                }
                catch (IOException) when (attempt < 10)
                {
                    Thread.Sleep(150);
                }
                catch (Exception ex)
                {
                    error = ex.Message; // сообщить, а не считать пустым (иначе следующая запись затёрла бы файл)
                    return null;
                }
            }
        }
    }
}

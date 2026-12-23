using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace AerBIM.Manager.Core.Clashes
{
    internal enum ModelClashScope
    {
        Model,      // вся модель
        View,       // активный вид
        Selection,  // выделенные элементы
    }

    /// <summary>Что и с чем проверять. Сохраняется вместе с результатом.</summary>
    internal sealed class ModelClashSettings
    {
        public const double DefaultToleranceMm = 10;

        public ModelClashScope Scope { get; set; }
        /// <summary>UniqueId вида проверки; пусто, если область — не вид.</summary>
        public string ViewUniqueId { get; set; } = "";
        public bool CheckSelf { get; set; } = true;
        public List<string> LinkUniqueIds { get; set; } = new List<string>();
        public List<string> HostGroups { get; set; } = new List<string>();
        public List<string> LinkGroups { get; set; } = new List<string>();
        public double ToleranceMm { get; set; } = DefaultToleranceMm;
    }

    /// <summary>Результат проверки модели. Без Revit API: читается и проверяется отдельно.</summary>
    internal sealed class ModelClashResult
    {
        public ModelClashSettings Settings { get; set; } = new ModelClashSettings();
        /// <summary>Время начала проверки в формате ClashItem.ChangedAt.</summary>
        public string CheckedAt { get; set; } = "";
        public string Model { get; set; } = "";
        /// <summary>Пользователь Revit, которому принадлежит файл результата; пусто — прежний результат из профиля.</summary>
        public string CheckedBy { get; set; } = "";
        /// <summary>Имя базы модели без «.json»: отличает файлы моделей «А» и «А.Б».</summary>
        public string ModelFile { get; set; } = "";
        public string ScopeName { get; set; } = "";
        public List<string> Against { get; set; } = new List<string>();
        public bool Complete { get; set; }
        public int FailedPairs { get; set; }
        public int NoSolidElements { get; set; }
        /// <summary>Непроверенные элементы (не больше <see cref="ModelClashStore.SkippedLimit"/>); null — результат без списка.</summary>
        public List<ModelClashSkipped> Skipped { get; set; }
        /// <summary>Сколько всего элементов не проверено.</summary>
        public int SkippedElements { get; set; }
        /// <summary>Пары с ошибкой булевой операции (не больше <see cref="ModelClashStore.FailedListLimit"/>).</summary>
        public List<ModelClashPair> FailedList { get; set; }
        /// <summary>Сколько всего таких пар; FailedPairs включает и пары с элементами без геометрии.</summary>
        public int BooleanFailedPairs { get; set; }
        public List<string> Warnings { get; set; } = new List<string>();
        public List<ModelClash> Clashes { get; set; } = new List<ModelClash>();

        // Методы, а не свойства: в файл результата не пишутся.
        public bool HasUncheckedList() => Skipped != null;

        /// <summary>Число для строки «Не проверено»; у результата без списка — по прежним счётчикам.</summary>
        public int Unchecked() => HasUncheckedList() ? SkippedElements + BooleanFailedPairs : NoSolidElements + FailedPairs;
    }

    internal sealed class ModelClashSkipped
    {
        public const string NoSolids = "нет твёрдых тел";
        public const string GeometryError = "ошибка геометрии";

        public ModelClashSide Element { get; set; } = new ModelClashSide();
        public string Reason { get; set; } = "";
    }

    internal sealed class ModelClashPair
    {
        public ModelClashSide A { get; set; } = new ModelClashSide();
        public ModelClashSide B { get; set; } = new ModelClashSide();
    }

    internal sealed class ModelClashSide
    {
        public long Id { get; set; }
        public string LinkUniqueId { get; set; } = "";
        public string File { get; set; } = "";
        public string Category { get; set; } = "";
        public string Family { get; set; } = "";
        public string Type { get; set; } = "";
        public string Name { get; set; } = "";
        public string Workset { get; set; } = "";

        public ClashSide ToSide() => new ClashSide
        {
            Id = Id, LinkUniqueId = LinkUniqueId ?? "", File = File ?? "", Category = Category ?? "",
            Family = Family ?? "", Type = Type ?? "", Name = Name ?? "", Workset = Workset ?? "",
        };
    }

    internal sealed class ModelClash
    {
        public string Key { get; set; } = "";
        public string Test { get; set; } = "";
        public string Group { get; set; } = "";
        public string Name { get; set; } = "";
        public double DepthMm { get; set; }
        /// <summary>Точка и габарит пересечения во внутренних футах текущей модели.</summary>
        public double[] Point { get; set; }
        public double[] BoxMin { get; set; }
        public double[] BoxMax { get; set; }
        public ModelClashSide A { get; set; } = new ModelClashSide();
        public ModelClashSide B { get; set; } = new ModelClashSide();

        public ClashItem ToItem(string source) => new ClashItem
        {
            FromModel = true, Source = source, Key = Key, Test = Test, Group = Group, Name = Name,
            Distance = Math.Round(DepthMm, MidpointRounding.AwayFromZero) + " мм",
            Point = Point, UnitToFeet = 1, BoxMin = BoxMin, BoxMax = BoxMax, Item1 = A.ToSide(), Item2 = B.ToSide(),
        };
    }

    /// <summary>Файл результата проверки: свой или коллеги.</summary>
    internal sealed class ModelClashFile
    {
        public string Path;
        public ModelClashResult Result;
        public bool Own;
    }

    /// <summary>
    /// Результаты проверки модели. База «&lt;модель&gt;.json» — это Source коллизий: статусы и комментарии пишет
    /// ClashStatusStore рядом с ней. Результат у каждого пользователя свой: «&lt;модель&gt;.&lt;пользователь&gt;.json».
    /// Где лежит база, решает <see cref="ClashFolder"/>.
    /// </summary>
    internal static class ModelClashStore
    {
        public const string FoundAgain = "Была отмечена исправленной, найдена снова";
        public const int SkippedLimit = 1000;
        public const int FailedListLimit = 200;

        public static string DefaultFolder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AerBIM", "clashes", "model");

        /// <summary>
        /// Ключ пары не зависит от номера и настроек проверки. Пара внутри текущей модели упорядочена;
        /// первый элемент пары со связью всегда из текущей модели.
        /// </summary>
        public static string PairKey(string elementA, string elementB, string linkUniqueId)
        {
            if (string.IsNullOrEmpty(linkUniqueId))
                return string.CompareOrdinal(elementA, elementB) <= 0
                    ? $"model|{elementA}|{elementB}" : $"model|{elementB}|{elementA}";
            return $"model|{elementA}|{linkUniqueId}|{elementB}";
        }

        /// <param name="modelPath">Путь файла-хранилища, иначе путь файла, иначе заголовок модели.</param>
        public static string PathFor(string modelPath, string folder = null)
        {
            string hash;
            using (var sha = SHA1.Create())
                hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes((modelPath ?? "").ToLowerInvariant())))
                    .Replace("-", "").Substring(0, 16);
            // Путь может быть облачным или сетевым: имя берётся после последнего разделителя без разбора пути.
            string name = (modelPath ?? "").Split('\\', '/').Last();
            if (name.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
            name = SafeName(name);
            if (name.Length > 60) name = name.Substring(0, 60);
            return Path.Combine(folder ?? DefaultFolder, $"{name}_{hash}.json");
        }

        public static string SafeName(string name) =>
            string.Concat((name ?? "").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

        /// <summary>
        /// Свой файл результата. Если такое имя занято другим владельцем или моделью (точки в именах) — с номером.
        /// </summary>
        public static string OwnResultPath(string store, string user)
        {
            string model = Path.GetFileNameWithoutExtension(store);
            string stem = Path.Combine(Path.GetDirectoryName(store), model + "." + SafeName(user));
            for (int number = 1; ; number++)
            {
                string path = stem + (number == 1 ? "" : "~" + number) + ".json";
                if (!File.Exists(path)) return path;
                ModelClashResult taken;
                try { taken = Read(path); }
                catch (InvalidDataException) { return path; } // свой повреждённый результат заменяется новым
                if (Same(taken.CheckedBy, user) && Same(taken.ModelFile, model)) return path;
            }
        }

        public static void SaveOwn(string store, string user, ModelClashResult result)
        {
            result.CheckedBy = user;
            result.ModelFile = Path.GetFileNameWithoutExtension(store);
            Save(OwnResultPath(store, user), result);
        }

        /// <summary>Все результаты модели: свой первым, дальше от новых к старым. Повреждённые — в warnings.</summary>
        public static List<ModelClashFile> Results(string store, string user, List<string> warnings)
        {
            var files = new List<ModelClashFile>();
            string folder = Path.GetDirectoryName(store), model = Path.GetFileNameWithoutExtension(store);
            if (!Directory.Exists(folder)) return files;
            var paths = Directory.GetFiles(folder, model + ".*.json")
                .Where(path => !path.EndsWith(".aerbim.json", StringComparison.OrdinalIgnoreCase)).ToList();
            if (File.Exists(store)) paths.Add(store); // прежний формат: один результат в самой базе
            foreach (string path in paths)
            {
                ModelClashResult result;
                try { result = Read(path); }
                catch (Exception ex) when (ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    PluginLog.Warn("clash.model.load", ex.Message);
                    warnings.Add(ex.Message);
                    continue;
                }
                bool legacy = Same(path, store);
                if (result == null || (!legacy && !Same(result.ModelFile, model))) continue;
                files.Add(new ModelClashFile { Path = path, Result = result, Own = legacy || Same(result.CheckedBy, user) });
            }
            files = files.OrderByDescending(file => file.Own).ThenByDescending(file => file.Result.CheckedAt, StringComparer.Ordinal).ToList();
            // Свой результат показывается один: новый вытесняет прежний из базы.
            return files.Where((file, index) => !file.Own || index == 0).ToList();
        }

        /// <summary>Переносит прежний результат и отметки из профиля в общую папку. Старые файлы не удаляются.</summary>
        public static void TransferFromProfile(ClashLocation location, string user, List<string> warnings)
        {
            if (!location.Shared) return;
            ClashStatusStore.Transfer(location.ProfileStore, location.Store);
            ModelClashFile old = Results(location.ProfileStore, user, warnings).FirstOrDefault(file => file.Own);
            if (old == null) return;
            ModelClashFile own = Results(location.Store, user, warnings).FirstOrDefault(file => file.Own);
            if (own == null || string.CompareOrdinal(old.Result.CheckedAt, own.Result.CheckedAt) > 0)
                SaveOwn(location.Store, user, old.Result);
        }

        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        public static void Save(string path, ModelClashResult result)
        {
            ClashFolder.EnsureFolder(path);
            DiagnosticFiles.WriteAtomic(path, new UTF8Encoding(false).GetBytes(Serializer().Serialize(result)), overwrite: true);
        }

        /// <summary>Нет файла — null. Повреждённый файл — исключение с причиной.</summary>
        public static ModelClashResult Read(string path)
        {
            if (!File.Exists(path)) return null;
            ModelClashResult result;
            try { result = Serializer().Deserialize<ModelClashResult>(File.ReadAllText(path, Encoding.UTF8)); }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
            {
                throw new InvalidDataException($"Файл результата «{path}» повреждён: {ex.Message}", ex);
            }
            if (result?.Settings == null || result.Clashes == null)
                throw new InvalidDataException($"Файл результата «{path}» повреждён.");
            return result;
        }

        /// <summary>Коллизии результата со статусами и комментариями.</summary>
        /// <param name="path">База модели.</param>
        public static ClashReport ToReport(string path, ModelClashResult result, string user = "")
        {
            var report = new ClashReport();
            report.Files.Add(path);
            if (result == null) return report;
            report.Items.AddRange(result.Clashes.Select(clash => clash.ToItem(path)));
            ClashStatusStore.Load(report);
            Recheck(report.Items, result.CheckedAt, user);
            return report;
        }

        /// <summary>
        /// Своё «Исправлено», поставленное до начала проверки, отменяется: коллизия найдена снова. Чужое остаётся:
        /// правка коллеги могла ещё не дойти синхронизацией. Файл статусов не меняется.
        /// </summary>
        public static void Recheck(IEnumerable<ClashItem> items, string checkedAt, string user = "")
        {
            foreach (ClashItem item in items)
            {
                item.Description = "";
                item.FixedByOtherFoundAgain = false;
                if (item.Status != ClashStatus.Fixed || string.CompareOrdinal(item.ChangedAt ?? "", checkedAt ?? "") >= 0) continue;
                if (string.IsNullOrEmpty(item.ChangedBy) || Same(item.ChangedBy, user))
                {
                    item.Status = ClashStatus.New;
                    item.Description = FoundAgain;
                }
                else
                {
                    item.FixedByOtherFoundAgain = true;
                    item.Description = $"Отмечена исправленной ({item.ChangedBy}, {ClashStatusStore.ShortTime(item.ChangedAt)}), " +
                        "но найдена снова: возможно, правка ещё не синхронизирована";
                }
            }
        }

        private static JavaScriptSerializer Serializer() => new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
    }
}

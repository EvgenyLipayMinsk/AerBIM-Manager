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
        public string ScopeName { get; set; } = "";
        public List<string> Against { get; set; } = new List<string>();
        public bool Complete { get; set; }
        public int FailedPairs { get; set; }
        public int NoSolidElements { get; set; }
        public List<string> Warnings { get; set; } = new List<string>();
        public List<ModelClash> Clashes { get; set; } = new List<ModelClash>();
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

    /// <summary>
    /// Последний результат проверки каждой модели в профиле пользователя. Файл результата — это Source коллизий:
    /// статусы и комментарии пишет ClashStatusStore рядом с ним.
    /// </summary>
    internal static class ModelClashStore
    {
        public const string FoundAgain = "Была отмечена исправленной, найдена снова";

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

        public static void Save(string path, ModelClashResult result)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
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
        public static ClashReport ToReport(string path, ModelClashResult result)
        {
            var report = new ClashReport();
            report.Files.Add(path);
            if (result == null) return report;
            report.Items.AddRange(result.Clashes.Select(clash => clash.ToItem(path)));
            ClashStatusStore.Load(report);
            Recheck(report.Items, result.CheckedAt);
            return report;
        }

        /// <summary>«Исправлено», поставленное до начала проверки, отменяется: коллизия найдена снова. Файл статусов не меняется.</summary>
        public static void Recheck(IEnumerable<ClashItem> items, string checkedAt)
        {
            foreach (ClashItem item in items)
            {
                if (item.Status != ClashStatus.Fixed || string.CompareOrdinal(item.ChangedAt ?? "", checkedAt ?? "") >= 0) continue;
                item.Status = ClashStatus.New;
                item.Description = FoundAgain;
            }
        }

        private static JavaScriptSerializer Serializer() => new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
    }
}

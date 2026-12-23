using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;

namespace AerBIM.Manager.Core
{
    internal sealed class ParameterIssue
    {
        public string Name;
        public string Guid;
        /// <summary>missing, categories, type_binding, other_guid.</summary>
        public string Kind;
        public List<BuiltInCategory> RequiredCategories = new List<BuiltInCategory>();
        public List<string> MissingCategoryNames = new List<string>();
        public List<string> ConflictingGuids = new List<string>();
        /// <summary>Категории без привязки (для окна проверки перед командами).</summary>
        public List<BuiltInCategory> MissingCategories = new List<BuiltInCategory>();
        /// <summary>Как привязывать при исправлении: у мощности бывает привязка к типу.</summary>
        public bool IsInstance = true;

        public bool CanFix => Kind == "missing" || Kind == "categories";

        public string Text()
        {
            switch (Kind)
            {
                case "missing": return $"• {Name}: нет в проекте";
                case "categories": return $"• {Name}: не привязан к категориям: {string.Join(", ", MissingCategoryNames)}";
                case "type_binding": return $"• {Name}: привязан к типу, нужен экземпляр (исправьте вручную)";
                default: return $"• {Name}: ожидается GUID {Guid}, в проекте найден одноимённый параметр ({string.Join(", ", ConflictingGuids)}). Исправьте вручную.";
            }
        }
    }

    /// <summary>Проверка: параметры плагина загружены в проект и привязаны к нужным категориям.</summary>
    internal static class PluginParameterCheck
    {
        public const string SharedParameterFileName = "ARBM_ФОП_2026_v1.1_КЖ.txt";
        public const string AddressCountName = "ARBM_SP_AddressCount";
        internal const string AddressCountGuid = "79278cb1-963e-45ab-8a03-e268207fa96b";

        private const BuiltInCategory E = BuiltInCategory.OST_ElectricalEquipment;
        private const BuiltInCategory D = BuiltInCategory.OST_DataDevices;
        private const BuiltInCategory M = BuiltInCategory.OST_MechanicalEquipment;
        private const BuiltInCategory F = BuiltInCategory.OST_FireAlarmDevices;
        private const BuiltInCategory C = BuiltInCategory.OST_CommunicationDevices;
        private const BuiltInCategory N = BuiltInCategory.OST_NurseCallDevices;

        // Категории: из описания параметров в ФОП и те, что дополнительно читает кабельный журнал.
        private static readonly (string name, string guid, BuiltInCategory[] categories)[] Required =
        {
            ("ADSK_Этаж", "9eabf56c-a6cd-4b5c-a9d0-e9223e19ea3f", new[] { D, M, E, F, N }),
            ("ADSK_Номинальная мощность", "b4d13aad-0763-4481-b015-63137342d077", new[] { C, N }),
            ("ARBM_ПС_Имя изделия", "35eb571f-b69e-46f0-9e78-5486534c77d5", new[] { D, M, E }),
            ("ARBM_ПСБ_БЦО", "ef58a2c7-310c-4b78-87fe-d42252e94229", new[] { D, M, C, F, N }),
            ("ARBM_ПСБ_Адрес устройства", "e43bd062-2df7-4433-a2fc-0a06f97c14aa", new[] { D, M, C, N }),
            ("ARBM_Корпус", "9b93f917-ea43-402f-9c79-eda536611406", new[] { D, M, F, E, N }),
            ("ARBM_Номер прибора", "2f418ccc-71db-441a-ab67-321c0154782e", new[] { D, M, F, E, N }),
            ("ARBM_Номер линии", "a5f85aa2-4c71-432a-aa66-c2f846bd7bfc", new[] { D, M, F, N }),
            ("ARBM_ЗКПС", "4734826e-02fe-4762-a0e8-d4058fb36926", new[] { D, M, F }),
            ("ARBM_SP_ElementMark", "1984e5cc-9eac-455b-b4c4-51f2bb2f53a6", new[] { D, M, F, C, N }),
            (AddressCountName, AddressCountGuid, new[] { D, F }),
        };

        private static readonly Dictionary<string, Guid> SharedGuidsByName = BuildSharedGuidsByName();

        private static Dictionary<string, Guid> BuildSharedGuidsByName()
        {
            var known = Required.ToDictionary(parameter => parameter.name, parameter => new Guid(parameter.guid),
                StringComparer.OrdinalIgnoreCase);
            known.Add("О_Этаж", known[MarkingSettings.DefaultFloorParameter]);
            var groupingGuid = new Guid("3de5f1a4-d560-4fa8-a74f-25d250fb3401");
            known.Add("ADSK_Группирование", groupingGuid);
            known.Add("О_Группирование", groupingGuid);
            return known;
        }

        internal static bool TryGetSharedGuid(string name, out Guid guid) =>
            SharedGuidsByName.TryGetValue(name ?? string.Empty, out guid);

        internal static bool TryResolveSharedGuid(string reference, out Guid guid) =>
            TryGetSharedGuid(reference, out guid) || (Guid.TryParse(reference, out guid) && guid != Guid.Empty);

        internal static bool IsKnownSharedGuid(Guid guid) => SharedGuidsByName.ContainsValue(guid);

        internal static bool IsStandardFloor(string name) =>
            TryResolveSharedGuid(name, out Guid guid) && guid == SharedGuidsByName[MarkingSettings.DefaultFloorParameter];

        public static string SharedParameterFilePath =>
            Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), SharedParameterFileName);

        public static List<ParameterIssue> Check(Document doc, bool includePower = true, bool includeDefaultFloor = true,
            IReadOnlyDictionary<string, BuiltInCategory[]> scope = null)
        {
            List<ProjectParameterInfo> parameters = ProjectParameterOperations.List(doc);

            var issues = new List<ParameterIssue>();
            foreach (var (name, guid, categories) in Required)
            {
                if (!includePower && name == "ADSK_Номинальная мощность") continue;
                if (!includeDefaultFloor && name == MarkingSettings.DefaultFloorParameter) continue;
                BuiltInCategory[] required = categories;
                if (scope != null && !scope.TryGetValue(name, out required)) continue;
                ParameterIssue issue = Evaluate(doc, parameters, name, new Guid(guid), required, false);
                if (issue != null) issues.Add(issue);
            }
            return issues;
        }

        /// <summary>Замечание по привязке одного параметра или null.</summary>
        /// <param name="typeAllowed">Привязка к типу допустима.</param>
        internal static ParameterIssue Evaluate(Document doc, List<ProjectParameterInfo> parameters, string name,
            Guid expectedGuid, BuiltInCategory[] required, bool typeAllowed)
        {
            ProjectParameterInfo existing = parameters.FirstOrDefault(parameter => parameter.Guid == expectedGuid);
            var issue = new ParameterIssue
            {
                Name = existing?.Name ?? name,
                Guid = expectedGuid.ToString(),
                RequiredCategories = required.ToList(),
            };
            if (existing == null)
            {
                var conflicts = parameters.Where(parameter => TryGetSharedGuid(parameter.Name, out Guid namedGuid) && namedGuid == expectedGuid).ToList();
                issue.Kind = conflicts.Count > 0 ? "other_guid" : "missing";
                issue.ConflictingGuids = conflicts.Select(parameter => parameter.Guid?.ToString() ?? "без GUID").Distinct().ToList();
                issue.MissingCategories = required.Where(c => Category.GetCategory(doc, c) != null).ToList();
                return issue;
            }

            if (!existing.IsInstance && !typeAllowed)
            {
                issue.Kind = "type_binding";
                return issue;
            }
            issue.IsInstance = existing.IsInstance;
            foreach (BuiltInCategory builtIn in required)
            {
                Category category = Category.GetCategory(doc, builtIn);
                if (category == null || existing.Binding.Categories.Contains(category)) continue;
                issue.MissingCategories.Add(builtIn);
                issue.MissingCategoryNames.Add(category.Name);
            }
            if (issue.MissingCategoryNames.Count == 0) return null;
            issue.Kind = "categories";
            return issue;
        }

        /// <summary>Параметр из таблицы плагина и его категории.</summary>
        internal static bool TryGetRequired(Guid guid, out BuiltInCategory[] categories)
        {
            categories = Required.FirstOrDefault(p => new Guid(p.guid) == guid).categories;
            return categories != null;
        }

        /// <summary>Загружает недостающие параметры из ФОП плагина и добавляет недостающие категории.
        /// Всё добавление — один шаг отмены.</summary>
        /// <param name="failures">Сюда попадают параметры, которые добавить не удалось.</param>
        public static List<string> Fix(Document doc, Application app, IEnumerable<ParameterIssue> issues, bool dryRun,
            ICollection<string> failures = null)
        {
            string file = SharedParameterFilePath;
            if (!File.Exists(file))
            {
                throw new FileNotFoundException("Рядом с надстройкой нет файла ФОП: " + file);
            }
            var log = new List<string>();
            using (TransactionGroup group = dryRun ? null : new TransactionGroup(doc, "AerBIM: добавить параметры из ФОП"))
            {
                if (group != null) RevitTransactions.Start(group);
                bool changed = false;
                foreach (ParameterIssue issue in issues.Where(i => i.CanFix))
                {
                    AddSharedParametersResult result = SharedParameterOperations.Add(doc, app, new AddSharedParametersRequest
                    {
                        FilePath = file,
                        Parameters = new List<string> { issue.Guid },
                        Categories = issue.RequiredCategories.Where(c => Category.GetCategory(doc, c) != null).Select(c => c.ToString()).ToList(),
                        IsInstance = issue.IsInstance,
                        DryRun = dryRun,
                    });
                    foreach (AddSharedParameterItemResult item in result.Items)
                    {
                        string line = $"{issue.Name}: {item.Status}" + (string.IsNullOrEmpty(item.Message) ? "" : " — " + item.Message);
                        log.Add(line);
                        changed |= item.IsChange;
                        if (item.IsChange || item.Status == "already_bound") continue;
                        PluginLog.Warn("parameters.fix", line);
                        failures?.Add($"{issue.Name}: {item.Message}");
                    }
                }
                if (group != null)
                {
                    if (changed) RevitTransactions.AssimilateOrThrow(group);
                    else group.RollBack();
                }
            }
            return log;
        }

        public static string Report(List<ParameterIssue> issues)
        {
            var text = new StringBuilder();
            foreach (ParameterIssue issue in issues) text.AppendLine(issue.Text());
            return text.ToString();
        }

        public static Dictionary<string, object> Run(Document doc, Application app, bool dryRun)
        {
            if (doc.IsFamilyDocument) throw new InvalidOperationException("Проверка выполняется только в проекте.");
            List<ParameterIssue> issues = Check(doc);
            List<string> log = issues.Any(i => i.CanFix) ? Fix(doc, app, issues, dryRun) : new List<string>();
            List<ParameterIssue> left = dryRun ? issues : Check(doc);
            return new Dictionary<string, object>
            {
                ["dryRun"] = dryRun,
                ["ok"] = left.Count == 0,
                ["issues"] = left.Select(i => new Dictionary<string, object>
                {
                    ["parameter"] = i.Name,
                    ["expectedGuid"] = i.Guid,
                    ["conflictingGuids"] = i.ConflictingGuids,
                    ["kind"] = i.Kind,
                    ["missingCategories"] = i.MissingCategoryNames,
                    ["canFix"] = i.CanFix,
                }).ToList(),
                ["actions"] = log,
                ["summary"] = left.Count == 0
                    ? "Все параметры плагина загружены и привязаны."
                    : dryRun ? $"Замечаний: {left.Count}. Для исправления повторите с dryRun=false." : $"Осталось замечаний: {left.Count}.",
            };
        }
    }
}

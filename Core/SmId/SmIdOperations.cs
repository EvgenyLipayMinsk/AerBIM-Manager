using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace PluginForRevit2022.Core
{
    internal sealed class SmIdRequest
    {
        public List<ElementId> Ids { get; set; } = new List<ElementId>();
        /// <summary>null — из настроек проекта.</summary>
        public string ObjectCode { get; set; }
        /// <summary>«семейство : тип» → ключ; дополняет правила проекта. Пустой ключ убирает правило.</summary>
        public Dictionary<string, string> Rules { get; set; } = new Dictionary<string, string>();
        /// <summary>null — из настроек проекта.</summary>
        public List<string> IssuedKeys { get; set; }
        /// <summary>null — из настроек проекта.</summary>
        public Dictionary<string, long> Starts { get; set; }
        public bool DryRun { get; set; } = true;
    }

    /// <summary>Строка плана: status — new, copy, has, nokey, skip, conflict, bad.</summary>
    internal sealed class SmIdRow
    {
        public ElementId Id;
        public string UniqueId;
        public string Category;
        public string Label;
        /// <summary>Имя BuiltInCategory; null — категория не участвует.</summary>
        public string CategoryKey;
        public string LevelName;
        public string Key;
        public string CurrentId;
        public string NewId;
        public string Status;
        public string Reason;
        /// <summary>Единственный или исходный носитель без записи владельца: записать владельца, не меняя ID.</summary>
        public bool StampOwner;
        internal double Elevation;
        internal string Sort;

        public Dictionary<string, object> ToDictionary() => new Dictionary<string, object>
        {
            ["id"] = RevitIds.IdOf(Id),
            ["category"] = Category,
            ["type"] = Label,
            ["level"] = LevelName,
            ["key"] = Key,
            ["currentId"] = CurrentId,
            ["newId"] = NewId,
            ["status"] = Status,
            ["reason"] = Reason,
        };
    }

    internal sealed class SmIdPlan
    {
        public List<SmIdRow> Rows = new List<SmIdRow>();
        public List<string> Warnings = new List<string>();
        public string ObjectCode;
        public List<string> BindingMissing = new List<string>();
        public bool NeedsVary;
        public int Written;
        public bool DryRun = true;
        internal SmIdProject Project;
        internal ElementId Storage;
        internal bool SettingsChanged;

        public int Count(string status) => Rows.Count(r => r.Status == status);
        public int NewCount => Rows.Count(r => r.NewId != null);

        public string Summary =>
            (DryRun ? "Предпросмотр. " : $"Записано ID: {Written}. ") +
            $"Новых: {Count("new")}, копиям: {Count("copy")}, уже с ID: {Count("has")}, без ключа: {Count("nokey")}, " +
            $"пропущено: {Count("skip")}, не определён оригинал: {Count("conflict")}, неверный формат: {Count("bad")}.";

        public Dictionary<string, object> ToDictionary()
        {
            const int max = 500;
            var groups = Rows.GroupBy(r => new { r.Category, r.Label, r.Key, r.Status, r.Reason })
                .Select(g => new Dictionary<string, object>
                {
                    ["category"] = g.Key.Category,
                    ["type"] = g.Key.Label,
                    ["key"] = g.Key.Key,
                    ["status"] = g.Key.Status,
                    ["reason"] = g.Key.Reason,
                    ["count"] = g.Count(),
                    ["newIds"] = SmIdRules.Ranges(g.Where(r => r.NewId != null).Select(r => r.NewId)),
                }).ToList();
            return new Dictionary<string, object>
            {
                ["dryRun"] = DryRun,
                ["objectCode"] = ObjectCode,
                ["parameterBindingMissing"] = BindingMissing,
                ["warnings"] = Warnings,
                ["groups"] = groups,
                ["rowCount"] = Rows.Count,
                ["rows"] = Rows.OrderBy(r => r.Status == "has" ? 1 : 0).Take(max).Select(r => r.ToDictionary()).ToList(),
                ["written"] = Written,
                ["summary"] = Summary + (DryRun ? " Для записи повторите с dryRun=false." : " Отменить можно через Ctrl+Z."),
            };
        }
    }

    internal sealed class SmIdIssue
    {
        /// <summary>duplicate, empty, format, key.</summary>
        public string Kind;
        public ElementId Id;
        public string Value;
        public string Category;
        public string Label;
        public string LevelName;
        public string Message;

        public Dictionary<string, object> ToDictionary() => new Dictionary<string, object>
        {
            ["kind"] = Kind,
            ["id"] = RevitIds.IdOf(Id),
            ["smId"] = Value,
            ["category"] = Category,
            ["type"] = Label,
            ["level"] = LevelName,
            ["message"] = Message,
        };
    }

    internal sealed class SmIdCheckResult
    {
        public List<SmIdIssue> Issues = new List<SmIdIssue>();
        public List<string> Warnings = new List<string>();
        public int WithId;
        public int ScopeCount;
        public int ScopeWithoutKey;

        public int Count(string kind) => Issues.Count(i => i.Kind == kind);

        public string Summary =>
            $"Элементов с ID в модели: {WithId}. Проверено на пустые: {ScopeCount} (без ключа не проверяются: {ScopeWithoutKey}). " +
            $"Дублей: {Count("duplicate")}, пустых: {Count("empty")}, неверный формат: {Count("format")}, ключ не по правилу: {Count("key")}.";

        public Dictionary<string, object> ToDictionary() => new Dictionary<string, object>
        {
            ["summary"] = Summary,
            ["warnings"] = Warnings,
            ["issueCount"] = Issues.Count,
            ["issues"] = Issues.Take(500).Select(i => i.ToDictionary()).ToList(),
        };
    }

    /// <summary>
    /// Выдача и проверка SM_ID. Одни и те же операции для кнопок и MCP. Модель целиком читается только
    /// по параметру ARBM_SM_ID и категориям SM, без геометрии.
    /// </summary>
    internal static class SmIdOperations
    {
        public const string LevelsLabel = "Уровни";
        public const string RoomsLabel = "Помещения";

        public static readonly BuiltInCategory[] SupportedCategories =
        {
            BuiltInCategory.OST_Levels,
            BuiltInCategory.OST_Rooms,
            BuiltInCategory.OST_Doors,
            BuiltInCategory.OST_CurtainWallPanels,
            BuiltInCategory.OST_SecurityDevices,
            BuiltInCategory.OST_DataDevices,
            BuiltInCategory.OST_CommunicationDevices,
            BuiltInCategory.OST_FireAlarmDevices,
            BuiltInCategory.OST_ElectricalEquipment,
            BuiltInCategory.OST_ElectricalFixtures,
            BuiltInCategory.OST_MechanicalEquipment,
            BuiltInCategory.OST_NurseCallDevices,
            BuiltInCategory.OST_TelephoneDevices,
            BuiltInCategory.OST_SpecialityEquipment,
            BuiltInCategory.OST_GenericModel,
        };

        // ---------- Выбор элементов ----------

        /// <summary>Уровни «этаж здания».</summary>
        public static List<Level> StoryLevels(Document doc) =>
            new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .Where(IsStory).OrderBy(l => l.ProjectElevation).ToList();

        private static bool IsStory(Element level) => level.get_Parameter(BuiltInParameter.LEVEL_IS_BUILDING_STORY)?.AsInteger() == 1;

        /// <summary>Элементы вида по категориям SM (помещения — стадии вида). Уровни добавляются отдельно.</summary>
        public static List<Element> ViewElements(Document doc, View view, ICollection<BuiltInCategory> categories = null)
        {
            List<BuiltInCategory> wanted = (categories ?? SupportedCategories).Where(c => c != BuiltInCategory.OST_Levels).ToList();
            if (wanted.Count == 0 || !FilteredElementCollector.IsViewValidForElementIteration(doc, view.Id)) return new List<Element>();
            ElementId phase = view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId();
            return new FilteredElementCollector(doc, view.Id)
                .WherePasses(new ElementMulticategoryFilter(wanted)).WhereElementIsNotElementType()
                .Where(e => !(e is Room) || phase == null || e.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId() == phase)
                .ToList();
        }

        /// <summary>Элементы вида по выбранным категориям; OST_Levels — все уровни «этаж здания».</summary>
        public static List<ElementId> Targets(Document doc, View view, ICollection<BuiltInCategory> categories)
        {
            var result = ViewElements(doc, view, categories).Select(e => e.Id).ToList();
            if (categories.Contains(BuiltInCategory.OST_Levels)) result.AddRange(StoryLevels(doc).Select(l => l.Id));
            return result;
        }

        /// <summary>Категории SM по именам или OST_*; пустой список — все.</summary>
        public static List<BuiltInCategory> ResolveCategories(Document doc, IList<string> names)
        {
            if (names == null || names.Count == 0) return SupportedCategories.ToList();
            var result = new List<BuiltInCategory>();
            foreach (string name in names)
            {
                var match = SupportedCategories.Where(bic => string.Equals(bic.ToString(), name, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Category.GetCategory(doc, bic)?.Name, name, StringComparison.CurrentCultureIgnoreCase)).ToList();
                if (match.Count == 0)
                    throw new ArgumentException($"Категория «{name}» не участвует в SM. Доступны: {string.Join(", ", SupportedCategories)}.");
                result.Add(match[0]);
            }
            return result;
        }

        public static BuiltInCategory? CategoryOf(Element element)
        {
            if (element?.Category == null) return null;
            long id = RevitIds.IdOf(element.Category.Id);
            foreach (BuiltInCategory bic in SupportedCategories)
                if ((int)bic == id) return bic;
            return null;
        }

        public static string LabelOf(Element element)
        {
            if (element is Level) return LevelsLabel;
            if (element is Room) return RoomsLabel;
            return OpsCommon.TypeLabel(element.Document, element.GetTypeId()) ?? element.Category?.Name ?? element.Name;
        }

        private static bool IsNested(Element element) => (element as FamilyInstance)?.SuperComponent != null;

        /// <summary>Ключ элемента: правило проекта, иначе ключ по умолчанию (уровни, помещения, двери). Вложенным ключ не даётся.</summary>
        private static string KeyOf(Element element, IDictionary<string, string> rules)
        {
            if (IsNested(element)) return null;
            if (rules.TryGetValue(LabelOf(element), out string key) && SmIdRules.IsKey(key)) return key;
            switch (CategoryOf(element))
            {
                case BuiltInCategory.OST_Levels: return SmIdRules.Level;
                case BuiltInCategory.OST_Rooms: return SmIdRules.Room;
                case BuiltInCategory.OST_Doors: return SmIdRules.Door;
                default: return null;
            }
        }

        public static bool KeyAllowed(Element element, string key) =>
            CategoryOf(element) is BuiltInCategory category && SmIdRules.KeysFor(category.ToString()).Contains(key);

        private static string SkipReason(Element element)
        {
            if (element is RevitLinkInstance) return "элементы связей не меняются";
            if (CategoryOf(element) == null) return "категория не участвует в SM";
            if (IsNested(element)) return "вложенное семейство: ID получает только родительское";
            if (element is Level && !IsStory(element)) return "уровень не отмечен как «Этаж здания»";
            if (element is Room room && (room.Location == null || room.Area <= 0)) return "помещение не размещено или не замкнуто";
            if (element.DesignOption != null && !element.DesignOption.IsPrimary) return "неосновной вариант конструкции";
            if (element.HasPhases() && element.DemolishedPhaseId != ElementId.InvalidElementId) return "снесён";
            return null;
        }

        // ---------- Чтение носителей ----------

        private sealed class Scanned
        {
            public SmIdCarrier Carrier;
            public Element Element;
        }

        /// <summary>Все элементы с непустым ARBM_SM_ID в проекте и загруженных связях.</summary>
        private static List<Scanned> Scan(Document doc, List<string> warnings)
        {
            var result = new List<Scanned>();
            Collect(doc, null);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (RevitLinkInstance link in LinkScope.LoadedLinks(doc))
            {
                Document linked = link.GetLinkDocument();
                string name = string.IsNullOrEmpty(linked.PathName) ? linked.Title : linked.PathName;
                if (seen.Add(name)) Collect(linked, linked.Title);
            }
            int unloaded = new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>()
                .Count(l => l.GetLinkDocument() == null);
            if (unloaded > 0) warnings.Add($"Выгруженных связей: {unloaded}. Их ID не учтены в уникальности.");
            return result;

            void Collect(Document source, string linkTitle)
            {
                var categories = new HashSet<ElementId>();
                foreach (BuiltInCategory bic in SupportedCategories)
                {
                    Category category = Category.GetCategory(source, bic);
                    if (category != null) categories.Add(category.Id);
                }
                ProjectParameterInfo bound = ProjectParameterOperations.FindByGuid(source, SmIdStore.ParameterGuid);
                if (bound != null)
                    foreach (Category category in bound.Binding.Categories) categories.Add(category.Id);
                else if (linkTitle == null) return;
                foreach (Element element in new FilteredElementCollector(source)
                    .WherePasses(new ElementMulticategoryFilter(categories.ToList())).WhereElementIsNotElementType())
                {
                    string value = SmIdStore.ValueOf(element);
                    if (string.IsNullOrEmpty(value)) continue;
                    result.Add(new Scanned
                    {
                        Element = element,
                        Carrier = new SmIdCarrier
                        {
                            Key = (linkTitle ?? "") + "|" + element.UniqueId,
                            Id = value,
                            IsOwner = SmIdStore.OwnerOf(element) == element.UniqueId,
                            IsLinked = linkTitle != null,
                        },
                    });
                }
            }
        }

        private static void CheckModel(Document doc, SmIdProject project, List<string> warnings)
        {
            if (!string.IsNullOrEmpty(project.Fingerprint) && project.Fingerprint != SmIdStore.Fingerprint(doc))
                warnings.Add("Модель сохранена под другим именем или отсоединена: счётчики SM_ID перешли из исходной модели. " +
                    "Если в работу идут обе модели, номера в них пересекутся.");
        }

        // ---------- Выдача ----------

        public static SmIdPlan Preview(Document doc, SmIdRequest request)
        {
            var plan = new SmIdPlan();
            (SmIdProject project, ElementId storage) = SmIdStore.Read(doc);
            plan.Project = project;
            plan.Storage = storage;
            CheckModel(doc, project, plan.Warnings);
            plan.SettingsChanged = ApplySettings(project, request);
            plan.ObjectCode = project.ObjectCode;

            var state = SmIdStore.ParameterState(doc);
            if (state.error != null) throw new InvalidOperationException(state.error);
            plan.BindingMissing = state.missingCategories;
            plan.NeedsVary = state.needsVary;
            var bindable = new HashSet<ElementId>(SmIdStore.Categories(doc).Select(c => c.Id));

            List<Scanned> scanned = Scan(doc, plan.Warnings);
            var duplicates = SmIdRules.Duplicates(scanned.Select(s => s.Carrier)).ToDictionary(d => d.Id, StringComparer.Ordinal);
            var issued = new HashSet<string>(project.IssuedKeys ?? SmIdRules.Keys.ToList(), StringComparer.Ordinal);

            foreach (ElementId id in request.Ids.Distinct())
            {
                Element element = doc.GetElement(id);
                if (element == null)
                    throw new ArgumentException($"Элемент id {RevitIds.IdOf(id)} не найден в проекте.");
                SmIdRow row = Row(doc, element);
                plan.Rows.Add(row);
                if (CategoryOf(element) != null && request.Rules.TryGetValue(row.Label, out string wanted) &&
                    !string.IsNullOrWhiteSpace(wanted) && !KeyAllowed(element, wanted.Trim().ToUpperInvariant()))
                    throw new ArgumentException($"«{row.Label}»: ключ {wanted} не подходит категории «{row.Category}». " +
                        $"Доступны: {string.Join(", ", SmIdRules.KeysFor(CategoryOf(element).ToString()))}.");
                if (element is RevitLinkInstance || CategoryOf(element) == null)
                {
                    Skip(row, SkipReason(element));
                    continue;
                }

                if (row.CurrentId.Length > 0)
                {
                    if (!SmIdRules.TryParse(row.CurrentId, out _, out string currentKey, out _))
                    {
                        row.Status = "bad";
                        row.Reason = "значение не соответствует формату ОБЪЕКТ_ТИП_НОМЕР, не меняется";
                        continue;
                    }
                    string self = "|" + element.UniqueId;
                    duplicates.TryGetValue(row.CurrentId, out SmIdDuplicate duplicate);
                    if (duplicate != null && duplicate.Owner == null)
                    {
                        row.Status = "conflict";
                        row.Reason = "ID повторяется, оригинал не определить: не меняется";
                        continue;
                    }
                    if (duplicate == null || duplicate.Owner.Key == self)
                    {
                        row.Status = "has";
                        row.Key = currentKey;
                        row.StampOwner = SmIdStore.OwnerOf(element) != element.UniqueId && SkipReason(element) == null &&
                            ModelEditAccess.Check(doc, new[] { id }).Count == 0;
                        continue;
                    }
                    row.Key = KeyOf(element, project.Rules) ?? currentKey;
                    row.Status = "copy";
                    row.Reason = "копия: оригинал сохраняет " + row.CurrentId;
                }
                else
                {
                    row.Key = KeyOf(element, project.Rules);
                    row.Status = "new";
                }

                string reason = SkipReason(element)
                    ?? (bindable.Contains(element.Category.Id) ? null : "к категории нельзя привязать параметр")
                    ?? (row.Key != null && !KeyAllowed(element, row.Key) ? $"ключ {row.Key} не подходит категории" : null)
                    ?? (row.Key != null && !issued.Contains(row.Key) ? $"ключ {row.Key} выдаёт другая модель (настройка проекта)" : null)
                    ?? (row.Key != null ? ModelEditAccess.Check(doc, new[] { id }).FirstOrDefault() : null);
                if (reason != null) Skip(row, reason);
                else if (row.Key == null)
                {
                    row.Status = "nokey";
                    row.Reason = "для типа не выбран ключ";
                }
            }

            Number(plan, scanned.Select(s => s.Carrier.Id));
            WarnLinkedSpatial(doc, plan);
            return plan;
        }

        private static void Skip(SmIdRow row, string reason)
        {
            row.Status = "skip";
            row.Reason = reason;
        }

        private static SmIdRow Row(Document doc, Element element)
        {
            Level level = element as Level ?? (element.LevelId == ElementId.InvalidElementId ? null : doc.GetElement(element.LevelId) as Level);
            if (level == null)
            {
                Parameter p = element.get_Parameter(BuiltInParameter.FAMILY_LEVEL_PARAM)
                    ?? element.get_Parameter(BuiltInParameter.INSTANCE_SCHEDULE_ONLY_LEVEL_PARAM);
                if (p != null && p.StorageType == StorageType.ElementId) level = doc.GetElement(p.AsElementId()) as Level;
            }
            return new SmIdRow
            {
                Id = element.Id,
                UniqueId = element.UniqueId,
                Category = element.Category?.Name ?? "",
                CategoryKey = CategoryOf(element)?.ToString(),
                Label = element is RevitLinkInstance ? element.Name : LabelOf(element),
                LevelName = level?.Name ?? "",
                Elevation = level?.ProjectElevation ?? double.MaxValue,
                CurrentId = SmIdStore.ValueOf(element),
                Sort = element is Room room ? room.Number : element is Level ? element.Name
                    : element.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString() ?? "",
            };
        }

        private static bool ApplySettings(SmIdProject project, SmIdRequest request)
        {
            bool changed = false;
            if (!string.IsNullOrWhiteSpace(request.ObjectCode))
            {
                string code = request.ObjectCode.Trim();
                if (!SmIdRules.IsObjectCode(code))
                    throw new ArgumentException($"Код объекта «{code}»: только латинские заглавные буквы и цифры, например OBJ1TEST.");
                changed |= code != project.ObjectCode;
                project.ObjectCode = code;
            }
            foreach (var rule in request.Rules)
            {
                string key = rule.Value?.Trim().ToUpperInvariant();
                if (string.IsNullOrEmpty(key))
                {
                    changed |= project.Rules.Remove(rule.Key);
                    continue;
                }
                if (!SmIdRules.IsKey(key))
                    throw new ArgumentException($"Неизвестный ключ «{rule.Value}». Ключи: {string.Join(", ", SmIdRules.Keys)}.");
                changed |= !project.Rules.TryGetValue(rule.Key, out string old) || old != key;
                project.Rules[rule.Key] = key;
            }
            if (request.IssuedKeys != null)
            {
                List<string> keys = SmIdRules.Keys.Where(request.IssuedKeys.Contains).ToList();
                List<string> stored = keys.Count == SmIdRules.Keys.Length ? null : keys;
                changed |= string.Join(",", stored ?? new List<string> { "*" }) != string.Join(",", project.IssuedKeys ?? new List<string> { "*" });
                project.IssuedKeys = stored;
            }
            if (request.Starts != null)
            {
                Dictionary<string, long> starts = request.Starts.Where(s => SmIdRules.IsKey(s.Key) && s.Value > 1).ToDictionary(s => s.Key, s => s.Value);
                changed |= starts.Count != project.Starts.Count || starts.Any(s => !project.Starts.TryGetValue(s.Key, out long old) || old != s.Value);
                project.Starts = starts;
            }
            return changed;
        }

        private static void Number(SmIdPlan plan, IEnumerable<string> existing)
        {
            List<SmIdRow> rows = plan.Rows.Where(r => r.Status == "new" || r.Status == "copy").ToList();
            SmIdProject project = plan.Project;
            Dictionary<string, long> found = SmIdRules.MaxNumbers(existing);
            // Счётчик не отстаёт от увиденных номеров: ID удалённого элемента повторно не выдаётся.
            foreach (var pair in found)
                if (!project.Counters.TryGetValue(pair.Key, out long counted) || counted < pair.Value) project.Counters[pair.Key] = pair.Value;
            if (rows.Count == 0 || plan.ObjectCode == null) return;
            var last = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (SmIdRow row in rows.OrderBy(r => r.Key, StringComparer.Ordinal).ThenBy(r => r.Elevation)
                .ThenBy(r => r.Sort, NaturalOrder.Instance).ThenBy(r => r.Label, NaturalOrder.Instance).ThenBy(r => RevitIds.IdOf(r.Id)))
            {
                string counter = SmIdRules.CounterKey(plan.ObjectCode, row.Key);
                if (!last.TryGetValue(counter, out long previous))
                {
                    project.Counters.TryGetValue(counter, out long stored);
                    found.TryGetValue(counter, out long max);
                    project.Starts.TryGetValue(row.Key, out long start);
                    previous = SmIdRules.NextNumber(stored, max, start) - 1;
                }
                last[counter] = previous + 1;
                row.NewId = SmIdRules.Format(plan.ObjectCode, row.Key, previous + 1);
            }
            foreach (var pair in last) project.Counters[pair.Key] = pair.Value;
        }

        /// <summary>LEVEL, ROOM, DOOR обычно выдаёт модель АР: предупредить, если такие элементы есть в связях.</summary>
        private static void WarnLinkedSpatial(Document doc, SmIdPlan plan)
        {
            var categories = new[]
            {
                (key: SmIdRules.Room, category: BuiltInCategory.OST_Rooms),
                (key: SmIdRules.Door, category: BuiltInCategory.OST_Doors),
                (key: SmIdRules.Level, category: BuiltInCategory.OST_Levels),
            };
            List<Document> links = LinkScope.LoadedLinks(doc).Select(l => l.GetLinkDocument()).ToList();
            foreach (var (key, category) in categories)
            {
                if (!plan.Rows.Any(r => r.Key == key && r.NewId != null)) continue;
                if (links.Any(l => new FilteredElementCollector(l).OfCategory(category).WhereElementIsNotElementType().Any()))
                    plan.Warnings.Add($"{key}: такие элементы есть в связанных файлах. Обычно этот ключ выдаёт модель АР — " +
                        "отключите его в настройках проекта, если ID выдаются там.");
            }
        }

        /// <summary>Записать ID. Всё или ничего: при ошибке откатываются и привязка, и значения.</summary>
        public static SmIdPlan Apply(Document doc, Application app, SmIdRequest request)
        {
            if (request.DryRun) return Preview(doc, request);
            if (doc.IsReadOnly) throw new InvalidOperationException("Документ открыт только для чтения.");

            SmIdPlan plan = Preview(doc, request);
            plan.DryRun = false;
            if (plan.ObjectCode == null && plan.Rows.Any(r => r.Status == "new" || r.Status == "copy"))
                throw new ArgumentException("Укажите код объекта (латинские заглавные буквы и цифры, например OBJ1TEST).");
            List<SmIdRow> writes = plan.Rows.Where(r => r.NewId != null || r.StampOwner).ToList();
            if (writes.Count == 0 && !plan.SettingsChanged) return plan;

            using (var group = new TransactionGroup(doc, "AerBIM: задать SM_ID"))
            {
                RevitTransactions.Start(group);
                if (plan.NewCount > 0) SmIdStore.EnsureParameter(doc, app);

                // Занять хранилище счётчиков и элементы до транзакции.
                ElementId lockElement = SmIdStore.LockElement(doc, plan.Storage);
                ModelEditAccess.Require(doc, writes.Select(r => r.Id).Concat(new[] { lockElement }).ToList());
                if (SmIdStore.Read(doc).storage != plan.Storage)
                    throw new InvalidOperationException("Настройки SM_ID в проекте изменились. Повторите предпросмотр.");

                var failures = new List<string>();
                var ownerFailures = new List<string>();
                using (var t = new Transaction(doc, "AerBIM: задать SM_ID"))
                {
                    RevitTransactions.Start(t);
                    foreach (SmIdRow row in writes)
                    {
                        Element element = doc.GetElement(row.Id);
                        if (row.NewId != null)
                        {
                            string error = RevitText.TrySet(element.get_Parameter(SmIdStore.ParameterGuid), SmIdStore.ParameterName, row.NewId);
                            if (error != null)
                            {
                                failures.Add($"id {RevitIds.IdOf(row.Id)}: {error}");
                                continue;
                            }
                            plan.Written++;
                        }
                        try
                        {
                            SmIdStore.SetOwner(element);
                        }
                        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                        {
                            ownerFailures.Add($"id {RevitIds.IdOf(row.Id)}: {ex.Message}");
                        }
                    }
                    plan.Project.Fingerprint = SmIdStore.Fingerprint(doc);
                    if (failures.Count == 0) SmIdStore.Save(doc, plan.Storage, plan.Project);
                    RevitTransactions.Finish(t, false, failures);
                }
                RevitTransactions.AssimilateOrThrow(group);

                if (ownerFailures.Count > 0)
                {
                    plan.Warnings.Add($"Не записана отметка владельца у {ownerFailures.Count} элементов: копии этих элементов плагин не отличит от оригинала.");
                    PluginLog.Warn("smid.owner", string.Join("; ", ownerFailures.Take(20)));
                }
            }
            PluginLog.Info("smid.assign", $"записано {plan.Written} | {plan.Summary}");
            return plan;
        }

        // ---------- Проверка ----------

        /// <param name="scope">Где искать пустые (элементы вида и уровни). Остальное проверяется по всей модели.</param>
        public static SmIdCheckResult Check(Document doc, IEnumerable<ElementId> scope)
        {
            var result = new SmIdCheckResult();
            SmIdProject project = SmIdStore.Read(doc).project;
            CheckModel(doc, project, result.Warnings);
            List<Scanned> scanned = Scan(doc, result.Warnings);
            List<Scanned> host = scanned.Where(s => !s.Carrier.IsLinked).ToList();
            result.WithId = host.Count;
            var byKey = scanned.ToDictionary(s => s.Carrier.Key, StringComparer.Ordinal);

            foreach (SmIdDuplicate duplicate in SmIdRules.Duplicates(scanned.Select(s => s.Carrier)))
            {
                foreach (SmIdCarrier carrier in duplicate.Carriers.Where(c => !c.IsLinked))
                {
                    bool linked = duplicate.Carriers.Any(c => c.IsLinked);
                    Add("duplicate", byKey[carrier.Key].Element, carrier.Id,
                        (duplicate.Owner == null ? "оригинал не определить, решите вручную"
                            : duplicate.Owner == carrier ? "оригинал, сохраняет номер" : "копия: «Задать SM_ID» выдаст новый номер") +
                        (linked ? "; такой же ID есть в связи" : ""));
                }
            }

            foreach (Scanned item in host)
            {
                if (!SmIdRules.TryParse(item.Carrier.Id, out _, out string key, out _))
                {
                    Add("format", item.Element, item.Carrier.Id, "не соответствует формату ОБЪЕКТ_ТИП_НОМЕР");
                    continue;
                }
                string expected = CategoryOf(item.Element) == null ? null : KeyOf(item.Element, project.Rules);
                if (!SmIdRules.IsKey(key)) Add("key", item.Element, item.Carrier.Id, $"неизвестный ключ {key}");
                else if (expected != null && expected != key) Add("key", item.Element, item.Carrier.Id, $"по правилу типа должен быть {expected}");
                else if (CategoryOf(item.Element) != null && !KeyAllowed(item.Element, key))
                    Add("key", item.Element, item.Carrier.Id, $"ключ {key} не подходит категории");
            }

            var issued = new HashSet<string>(project.IssuedKeys ?? SmIdRules.Keys.ToList(), StringComparer.Ordinal);
            foreach (ElementId id in scope.Distinct())
            {
                Element element = doc.GetElement(id);
                if (element == null || SkipReason(element) != null) continue;
                result.ScopeCount++;
                string key = KeyOf(element, project.Rules);
                if (key == null) result.ScopeWithoutKey++;
                else if (issued.Contains(key) && SmIdStore.ValueOf(element).Length == 0)
                    Add("empty", element, "", $"нет ID (ключ {key})");
            }
            return result;

            void Add(string kind, Element element, string value, string message)
            {
                SmIdRow row = Row(doc, element);
                result.Issues.Add(new SmIdIssue
                {
                    Kind = kind, Id = element.Id, Value = value, Category = row.Category,
                    Label = row.Label, LevelName = row.LevelName, Message = message,
                });
            }
        }

        // ---------- Выгрузка ----------

        /// <summary>CSV всех элементов проекта с ID: ID, UniqueId, семейство, тип, уровень, помещение.</summary>
        public static string Csv(Document doc)
        {
            var rows = new List<string[]> { new[] { "ID", "UniqueId", "Семейство", "Тип", "Уровень", "Помещение" } };
            List<Scanned> host = Scan(doc, new List<string>()).Where(s => !s.Carrier.IsLinked).ToList();
            foreach (Scanned item in host.OrderBy(s => s.Carrier.Id, NaturalOrder.Instance))
            {
                Element element = item.Element;
                var type = doc.GetElement(element.GetTypeId()) as ElementType;
                SmIdRow row = Row(doc, element);
                rows.Add(new[]
                {
                    item.Carrier.Id, element.UniqueId,
                    type?.FamilyName ?? element.Category?.Name ?? "",
                    type?.Name ?? element.Name,
                    row.LevelName, RoomOf(doc, element),
                });
            }
            return SmIdRules.Csv(rows);
        }

        /// <summary>Помещение элемента: из проекта, иначе по точке в связанных файлах.</summary>
        private static string RoomOf(Document doc, Element element)
        {
            if (element is Level) return "";
            if (element is Room self) return RoomText(self);
            if (!(element is FamilyInstance instance)) return "";
            var phase = doc.GetElement(instance.CreatedPhaseId) as Phase;
            Room room = phase == null ? instance.Room : instance.get_Room(phase) ?? instance.get_ToRoom(phase) ?? instance.get_FromRoom(phase);
            if (room != null) return RoomText(room);
            XYZ point = (element.Location as LocationPoint)?.Point;
            if (point == null) return "";
            foreach (RevitLinkInstance link in LinkScope.LoadedLinks(doc))
            {
                Room linked = link.GetLinkDocument().GetRoomAtPoint(link.GetTotalTransform().Inverse.OfPoint(point));
                if (linked != null) return RoomText(linked);
            }
            return "";
        }

        private static string RoomText(Room room) =>
            (room.Number + " " + room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString()).Trim();
    }
}

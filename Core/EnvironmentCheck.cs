using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace AerBIM.Manager.Core
{
    /// <summary>Что нужно команде от одного параметра.</summary>
    internal sealed class EnvironmentRequirement
    {
        /// <summary>Имя параметра плагина или GUID своего параметра этажа.</summary>
        public string Name;
        public BuiltInCategory[] Categories;
        public string Purpose;
        public bool Optional;
    }

    /// <summary>Проверка перед конкретной командой.</summary>
    internal sealed class EnvironmentPlan
    {
        public string Command;
        public string Title;
        public string System;
        public bool IsMarking;
        /// <summary>Набор требований по ссылке на параметр этажа (null — этаж настроен с ошибкой).</summary>
        public Func<string, List<EnvironmentRequirement>> Requirements;
    }

    /// <summary>Строка окна проверки. Публичный класс: на него привязана таблица.</summary>
    public sealed class EnvironmentFinding
    {
        public string State { get; set; }
        public string Parameter { get; set; }
        public string Purpose { get; set; }
        public string Categories { get; set; }
        public string Action { get; set; }
        internal bool Blocking;
        internal bool Optional;
        /// <summary>Заполнено, если плагин может исправить сам.</summary>
        internal ParameterIssue Issue;
    }

    /// <summary>
    /// Наборы требований маркировки и кабельного журнала и их проверка. Параметр считается на месте,
    /// если он привязан в проекте или есть во всех типах семейств категории.
    /// </summary>
    internal static class EnvironmentCheck
    {
        private const string Product = "ARBM_ПС_Имя изделия";
        private const string Zkps = "ARBM_ЗКПС";
        private const string Power = "ADSK_Номинальная мощность";
        private const BuiltInCategory Controller = DeviceCategories.Controller;
        private const BuiltInCategory Routes = BuiltInCategory.OST_MechanicalEquipment;

        public static List<EnvironmentRequirement> Marking(MarkDevicesRequest request, string floor)
        {
            string system = request.System == "aps" || request.System == "souye" ? request.System : "security";
            BuiltInCategory[] devices = DeviceCategories.For(system).ToArray();
            BuiltInCategory[] devicesAndController = devices.Append(Controller).ToArray();
            var list = new List<EnvironmentRequirement>
            {
                Need(Product, "Обозначение прибора", Controller),
                Need(DeviceMarkingOperations.ParamBco, "Код БЦО в адресе", devices),
                Need(DeviceMarkingOperations.ParamMark, "Номер устройства", devices),
            };
            if (request.System == "aps") list.Add(Need(PluginParameterCheck.AddressCountName, "Сколько адресов занимает устройство", devices));
            if (floor != null)
                list.Add(Need(floor, "Этаж", request.Order == "route" ? devicesAndController.Append(Routes).ToArray() : devicesAndController));

            if (request.System == "security")
            {
                list.Add(Need(DeviceMarkingOperations.ParamAddress, "Адрес устройства (прибор и линия)", devices));
                return list;
            }

            if (!request.FunctionalZones || !string.IsNullOrWhiteSpace(request.Building))
                list.Add(Need(DeviceMarkingOperations.ParamBuilding, "Корпус", request.FunctionalZones ? devices : devicesAndController));
            list.Add(Need(DeviceMarkingOperations.ParamController, "Номер прибора", request.System == "souye" ? devicesAndController : devices));
            list.Add(Need(DeviceMarkingOperations.ParamLine, "Номер линии", devices));
            return list;
        }

        public static List<EnvironmentRequirement> Journal(string system, string floor, bool functionalZones)
        {
            BuiltInCategory[] devices = DeviceCategories.For(system).ToArray();
            BuiltInCategory[] devicesAndController = devices.Append(Controller).ToArray();
            var list = new List<EnvironmentRequirement>();
            if (system == "souye")
            {
                list.Add(Need(Product, "Название стойки", Controller));
                // В режиме функциональных зон журнал СОУЭ обходится без корпуса (SouyeDataCollector).
                list.Add(functionalZones ? Wish(DeviceMarkingOperations.ParamBuilding, "Корпус (в режиме зон не обязателен)", devicesAndController)
                    : Need(DeviceMarkingOperations.ParamBuilding, "Корпус", devicesAndController));
                list.Add(Need(DeviceMarkingOperations.ParamController, "Номер прибора", devicesAndController));
                list.Add(Need(DeviceMarkingOperations.ParamBco, "Код БЦО в адресе", devices));
                list.Add(Need(DeviceMarkingOperations.ParamLine, "Номер линии", devices));
                list.Add(Need(DeviceMarkingOperations.ParamMark, "Номер устройства", devices));
                list.Add(Need(Power, "Мощность для сечения кабеля", devices));
            }
            else
            {
                list.Add(Need(Product, "Обозначение прибора", Controller));
                list.Add(Need(DeviceMarkingOperations.ParamBco, "Код БЦО в адресе", devices));
                list.Add(Need(DeviceMarkingOperations.ParamMark, "Номер устройства", devices));
                if (system == "aps")
                {
                    list.Add(Need(DeviceMarkingOperations.ParamBuilding, "Корпус", devices));
                    list.Add(Need(DeviceMarkingOperations.ParamController, "Номер прибора", devices));
                    list.Add(Need(DeviceMarkingOperations.ParamLine, "Номер линии", devices));
                    // Без параметра устройство занимает один адрес (ApsAddressBlock).
                    list.Add(Wish(PluginParameterCheck.AddressCountName, "Устройства на несколько адресов", devices));
                    list.Add(Wish(Zkps, "Зона контроля в обозначении", devices));
                }
                else
                {
                    list.Add(Need(DeviceMarkingOperations.ParamAddress, "Адрес устройства (прибор и линия)", devices));
                }
            }
            if (floor != null)
            {
                list.Add(Need(floor, "Этаж", devicesAndController));
                list.Add(Wish(floor, "Этаж трасс (иначе берётся уровень)", Routes));
            }
            return list;
        }

        private static EnvironmentRequirement Need(string name, string purpose, params BuiltInCategory[] categories) =>
            new EnvironmentRequirement { Name = name, Purpose = purpose, Categories = categories };

        private static EnvironmentRequirement Wish(string name, string purpose, params BuiltInCategory[] categories) =>
            new EnvironmentRequirement { Name = name, Purpose = purpose, Categories = categories, Optional = true };

        public static List<EnvironmentFinding> Check(Document doc, EnvironmentPlan plan)
        {
            var findings = new List<EnvironmentFinding>();
            string floor = null;
            try
            {
                floor = MarkingSettings.CurrentFloorParameter();
                if (PluginParameterCheck.IsStandardFloor(floor)) floor = MarkingSettings.DefaultFloorParameter;
            }
            catch (ArgumentException ex)
            {
                PluginLog.Warn("environment.floor", ex.Message);
                findings.Add(Block("Параметр этажа", "Этаж", ex.Message + " Откройте «Настройки маркировки»."));
            }

            if (plan.IsMarking && !MarkingSettings.Load().AnyInLine(plan.System))
                findings.Add(Block("Семейства системы", "Что маркировать",
                    "В «Настройках маркировки» отметьте семейства галочкой этой системы."));

            List<ProjectParameterInfo> parameters = ProjectParameterOperations.List(doc);
            var samples = new Dictionary<BuiltInCategory, List<Element>>();
            foreach (EnvironmentRequirement requirement in plan.Requirements(floor))
            {
                if (!PluginParameterCheck.TryResolveSharedGuid(requirement.Name, out Guid guid)) continue;
                bool known = PluginParameterCheck.TryGetRequired(guid, out _);
                bool typeAllowed = requirement.Name == Power;
                ParameterIssue issue = PluginParameterCheck.Evaluate(doc, parameters,
                    known ? requirement.Name : "Параметр этажа " + requirement.Name, guid, requirement.Categories, typeAllowed);
                if (issue == null) continue;

                List<BuiltInCategory> open = issue.MissingCategories;
                if (issue.Kind == "missing" || issue.Kind == "categories")
                {
                    open = open.Where(c => !FamiliesCover(doc, c, guid, typeAllowed, samples)).ToList();
                    if (open.Count == 0) continue;
                }
                else if (issue.Kind == "type_binding" || open.Count == 0)
                {
                    open = requirement.Categories.ToList();
                }

                bool fixable = known && issue.CanFix;
                bool blocking = guid == new Guid(PluginParameterCheck.AddressCountGuid) && !issue.CanFix;
                findings.Add(new EnvironmentFinding
                {
                    State = blocking ? "Блокирует" : requirement.Optional ? "Желательно" : fixable ? "Не хватает" : "Исправить вручную",
                    Parameter = issue.Name,
                    Purpose = requirement.Purpose,
                    Categories = string.Join(", ", open.Select(c => Category.GetCategory(doc, c)?.Name).Where(n => n != null)),
                    Action = ActionText(issue, known),
                    Blocking = blocking,
                    Optional = requirement.Optional && !blocking,
                    Issue = fixable ? issue : null,
                });
            }
            return findings.OrderBy(f => f.Blocking ? 0 : f.Optional ? 2 : 1).ToList();
        }

        private static EnvironmentFinding Block(string parameter, string purpose, string action) => new EnvironmentFinding
        {
            State = "Блокирует", Parameter = parameter, Purpose = purpose, Categories = "", Action = action, Blocking = true,
        };

        private static string ActionText(ParameterIssue issue, bool known)
        {
            switch (issue.Kind)
            {
                case "type_binding":
                    return "Привязан к типу, нужен экземпляр. Исправьте вручную.";
                case "other_guid":
                    return $"В проекте одноимённый параметр с другим GUID ({string.Join(", ", issue.ConflictingGuids)}). Замените вручную.";
                default:
                    if (!known) return "Добавьте кнопкой «Параметры из ФОП».";
                    return issue.Kind == "missing" ? "Добавить из ФОП плагина" : "Добавить категории";
            }
        }

        /// <summary>Есть ли параметр внутри всех типоразмеров категории, размещённых в модели.</summary>
        private static bool FamiliesCover(Document doc, BuiltInCategory category, Guid guid, bool typeAllowed,
            Dictionary<BuiltInCategory, List<Element>> cache)
        {
            if (!cache.TryGetValue(category, out List<Element> samples))
            {
                // Вложенные семейства команды не маркируют.
                cache[category] = samples = new FilteredElementCollector(doc).OfCategory(category).WhereElementIsNotElementType()
                    .Where(e => (e as FamilyInstance)?.SuperComponent == null)
                    .GroupBy(e => e.GetTypeId()).Select(g => g.First()).ToList();
            }
            return samples.Count > 0 && samples.All(e => e.get_Parameter(guid) != null ||
                (typeAllowed && doc.GetElement(e.GetTypeId())?.get_Parameter(guid) != null));
        }
    }
}

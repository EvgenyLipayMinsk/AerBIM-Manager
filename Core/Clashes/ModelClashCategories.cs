using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace AerBIM.Manager.Core.Clashes
{
    /// <summary>Группы категорий проверки модели. Ключ сохраняется в настройках.</summary>
    internal static class ModelClashCategories
    {
        internal sealed class Group
        {
            public string Key, Label;
            public bool DefaultOn;
            public BuiltInCategory[] Categories;
        }

        private static Group Of(string key, string label, params BuiltInCategory[] categories) =>
            new Group { Key = key, Label = label, DefaultOn = true, Categories = categories };

        private static Group Off(string key, string label, params BuiltInCategory[] categories) =>
            new Group { Key = key, Label = label, Categories = categories };

        public static readonly IReadOnlyList<Group> All = new[]
        {
            Of("trays", "Лотки и короба", BuiltInCategory.OST_CableTray, BuiltInCategory.OST_CableTrayFitting,
                BuiltInCategory.OST_Conduit, BuiltInCategory.OST_ConduitFitting),
            Of("pipes", "Трубы", BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_FlexPipeCurves,
                BuiltInCategory.OST_PipeFitting, BuiltInCategory.OST_PipeAccessory),
            Of("ducts", "Воздуховоды", BuiltInCategory.OST_DuctCurves, BuiltInCategory.OST_FlexDuctCurves,
                BuiltInCategory.OST_DuctFitting, BuiltInCategory.OST_DuctAccessory, BuiltInCategory.OST_DuctTerminal),
            Of("sprinklers", "Спринклеры", BuiltInCategory.OST_Sprinklers),
            Of("equipment", "Оборудование", BuiltInCategory.OST_MechanicalEquipment, BuiltInCategory.OST_ElectricalEquipment,
                BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_SpecialityEquipment),
            Of("devices", "Электрические и слаботочные устройства", DeviceCategories.LineDevices
                .Concat(DeviceCategories.UnmarkedLowCurrent).Concat(new[] { BuiltInCategory.OST_LightingFixtures }).ToArray()),
            Of("walls", "Стены", BuiltInCategory.OST_Walls, BuiltInCategory.OST_CurtainWallPanels,
                BuiltInCategory.OST_CurtainWallMullions),
            Of("floors", "Перекрытия и крыши", BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs),
            Of("columns", "Колонны", BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns),
            Of("framing", "Балки и каркас", BuiltInCategory.OST_StructuralFraming),
            Of("foundations", "Фундаменты", BuiltInCategory.OST_StructuralFoundation),
            Of("ceilings", "Потолки", BuiltInCategory.OST_Ceilings),
            Of("openings", "Двери и окна", BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows),
            Of("stairs", "Лестницы и ограждения", BuiltInCategory.OST_Stairs, BuiltInCategory.OST_StairsRailing),
            Off("insulation", "Изоляция", BuiltInCategory.OST_PipeInsulations, BuiltInCategory.OST_DuctInsulations),
            Off("furniture", "Мебель и обобщённые модели", BuiltInCategory.OST_Furniture,
                BuiltInCategory.OST_FurnitureSystems, BuiltInCategory.OST_GenericModel),
        };

        public static List<BuiltInCategory> Resolve(ICollection<string> keys) =>
            All.Where(group => keys.Contains(group.Key)).SelectMany(group => group.Categories).Distinct().ToList();
    }
}

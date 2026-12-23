using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace AerBIM.Manager.Core
{
    /// <summary>Параметр проекта: определение, привязанное к категориям (Управление → Параметры проекта).</summary>
    internal sealed class ProjectParameterInfo
    {
        public long Id { get; set; }
        public string Name { get; set; }
        public bool IsShared { get; set; }
        public Guid? Guid { get; set; }
        public bool IsInstance { get; set; }
        public List<string> Categories { get; set; } = new List<string>();
        public string GroupLabel { get; set; }

        internal InternalDefinition Definition { get; set; }
        internal ElementBinding Binding { get; set; }

        public Dictionary<string, object> ToDictionary() => new Dictionary<string, object>
        {
            ["id"] = Id,
            ["name"] = Name,
            ["kind"] = IsShared ? "shared" : "project",
            ["guid"] = Guid?.ToString(),
            ["binding"] = IsInstance ? "instance" : "type",
            ["group"] = GroupLabel,
            ["categories"] = Categories,
        };
    }

    /// <summary>Строка окна удаления. Публичный класс: на него привязана таблица.</summary>
    public sealed class ParameterRow : System.ComponentModel.INotifyPropertyChanged
    {
        private bool _selected;
        internal ElementId Id;
        internal Guid? SharedGuid;
        public string Name { get; set; }
        public string Kind { get; set; }
        public string Binding { get; set; }
        public string Categories { get; set; }

        public bool Selected
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Selected)));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
    }

    /// <summary>Операции с параметрами проекта. Без UI: используются кнопками и MCP.</summary>
    internal static class ProjectParameterOperations
    {
        public static List<ProjectParameterInfo> List(Document doc)
        {
            var result = new List<ProjectParameterInfo>();
            DefinitionBindingMapIterator it = doc.ParameterBindings.ForwardIterator();
            while (it.MoveNext())
            {
                if (!(it.Key is InternalDefinition definition) || !(it.Current is ElementBinding binding))
                {
                    continue;
                }

                var shared = doc.GetElement(definition.Id) as SharedParameterElement;
                result.Add(new ProjectParameterInfo
                {
                    Id = RevitIds.IdOf(definition.Id),
                    Name = definition.Name,
                    IsShared = shared != null,
                    Guid = shared?.GuidValue,
                    IsInstance = binding is InstanceBinding,
                    Categories = binding.Categories.Cast<Category>().Select(c => c.Name).OrderBy(n => n).ToList(),
                    GroupLabel = SafeGroupLabel(definition),
                    Definition = definition,
                    Binding = binding,
                });
            }
            return result.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        /// <summary>Привязанный параметр проекта с этим GUID общего параметра, или null.</summary>
        public static ProjectParameterInfo FindByGuid(Document doc, Guid guid) =>
            List(doc).FirstOrDefault(p => p.Guid == guid);

        public static ProjectParameterInfo Resolve(Document doc, long? id, string name)
        {
            if (id == null && string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Укажите id или name параметра. Список: list_project_parameters.");
            }

            List<ProjectParameterInfo> all = List(doc);
            if (id != null)
            {
                ProjectParameterInfo byId = all.FirstOrDefault(p => p.Id == id.Value)
                    ?? throw new ArgumentException($"Параметр проекта с id {id} не найден.");
                if (!string.IsNullOrWhiteSpace(name) && !string.Equals(byId.Name, name, StringComparison.CurrentCulture))
                {
                    throw new ArgumentException($"id {id} принадлежит параметру «{byId.Name}», а не «{name}».");
                }
                return byId;
            }

            List<ProjectParameterInfo> matches = all.Where(p => string.Equals(p.Name, name, StringComparison.CurrentCulture)).ToList();
            if (matches.Count == 0)
            {
                throw new ArgumentException($"Параметр проекта «{name}» не найден.");
            }
            if (matches.Count > 1)
            {
                throw new ArgumentException(
                    $"Найдено {matches.Count} параметра с именем «{name}» (id: {string.Join(", ", matches.Select(m => m.Id))}). Укажите id.");
            }
            return matches[0];
        }

        /// <summary>Все параметры документа, включая общие без привязки и глобальные.</summary>
        public static List<ParameterRow> Rows(Document doc) =>
            new FilteredElementCollector(doc).OfClass(typeof(ParameterElement)).Cast<ParameterElement>()
                .Select(p => RowOf(doc, p))
                .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

        private static ParameterRow RowOf(Document doc, ParameterElement p)
        {
            var row = new ParameterRow
            {
                Id = p.Id,
                SharedGuid = (p as SharedParameterElement)?.GuidValue,
                Name = p.Name,
                Kind = p is GlobalParameter ? "Глобальный" : p is SharedParameterElement ? "Общий" : "Параметр проекта",
                Binding = "не привязан",
                Categories = "—",
            };
            try
            {
                if (!(p is GlobalParameter) && doc.ParameterBindings.get_Item(p.GetDefinition()) is ElementBinding binding)
                {
                    row.Binding = binding is InstanceBinding ? "Экземпляр" : "Тип";
                    List<string> names = binding.Categories.Cast<Category>().Select(c => c.Name).OrderBy(n => n).ToList();
                    if (names.Count > 0) row.Categories = string.Join(", ", names);
                }
            }
            catch (Exception ex)
            {
                PluginLog.Warn("parameters.row", $"{row.Name}: {ex.Message}");
            }
            return row;
        }

        /// <summary>
        /// Удаляет параметры одной транзакцией. dryRun: удаление с откатом — показывает,
        /// что будет удалено вместе с параметрами.
        /// </summary>
        /// <returns>Сколько элементов удалено всего и какие из них — зависимые.</returns>
        public static (int deleted, List<long> dependents) RemoveMany(Document doc, IList<ElementId> ids, bool dryRun,
            string transactionName = "AerBIM: удалить параметры")
        {
            if (doc.IsReadOnly)
            {
                throw new InvalidOperationException("Документ открыт только для чтения.");
            }

            var own = new HashSet<long>(ids.Select(RevitIds.IdOf));
            ICollection<ElementId> deleted;
            using (ModelTransaction transaction = ModelTransaction.Start(doc, transactionName))
            {
                deleted = doc.Delete(ids);
                if (!dryRun) transaction.Commit(); // без Commit транзакция откатывается
            }
            return (deleted.Count, deleted.Select(RevitIds.IdOf).Where(x => !own.Contains(x)).ToList());
        }

        /// <summary>Удаление одного параметра с ответом для MCP.</summary>
        public static Dictionary<string, object> Remove(Document doc, ProjectParameterInfo target, bool dryRun)
        {
            var (deleted, dependents) = RemoveMany(doc, new[] { RevitIds.ToElementId(target.Id) }, dryRun,
                $"AerBIM: удалить параметр «{target.Name}»");
            return new Dictionary<string, object>
            {
                ["dryRun"] = dryRun,
                ["parameter"] = target.ToDictionary(),
                ["deletedElementCount"] = deleted,
                ["dependentElementIds"] = dependents.Take(50).ToList(),
                ["message"] = dryRun
                    ? $"Предпросмотр: будет удалён параметр «{target.Name}» и зависимых элементов: {dependents.Count}. " +
                      "Значения параметра во всех элементах будут потеряны. Для удаления повторите с dryRun=false."
                    : $"Параметр «{target.Name}» удалён (зависимых элементов: {dependents.Count}). Отменить можно в Revit через Ctrl+Z.",
            };
        }

        internal static string SafeGroupLabel(Definition definition) => RevitCompat.GroupLabel(definition);
    }
}

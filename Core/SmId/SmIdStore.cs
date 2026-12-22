using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;

namespace PluginForRevit2022.Core
{
    /// <summary>Настройки и счётчики SM_ID, общие для проекта.</summary>
    internal sealed class SmIdProject
    {
        public string ObjectCode { get; set; }
        /// <summary>«семейство : тип» → ключ.</summary>
        public Dictionary<string, string> Rules { get; set; } = new Dictionary<string, string>();
        /// <summary>Ключи, которые выдаёт эта модель; null — все.</summary>
        public List<string> IssuedKeys { get; set; }
        /// <summary>Последний выданный номер по «ОБЪЕКТ_ТИП».</summary>
        public Dictionary<string, long> Counters { get; set; } = new Dictionary<string, long>();
        /// <summary>Начальный номер по ключу.</summary>
        public Dictionary<string, long> Starts { get; set; } = new Dictionary<string, long>();
        public string Fingerprint { get; set; }
    }

    /// <summary>Параметр ARBM_SM_ID и хранение SM_ID в модели (Extensible Storage).</summary>
    internal static class SmIdStore
    {
        public const string ParameterName = "ARBM_SM_ID";
        public const string SharedParameterFileName = "AerBIM_SM_Parameters.txt";
        public static readonly Guid ParameterGuid = new Guid("2b84d7a1-7310-4ce9-aa8a-48575494d1e9");

        private static readonly Guid ProjectSchemaId = new Guid("6F1B7C9E-2E0A-4F4C-9C55-3B1B8E3C7A10");
        private static readonly Guid OwnerSchemaId = new Guid("A3D5E2B4-58C1-4B8A-8E0F-9D4A6C2F5B21");

        public static string SharedParameterFilePath =>
            Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), SharedParameterFileName);

        // ---------- Параметр ----------

        /// <summary>Категории, которые могут нести SM_ID; false в <paramref name="bindable"/> — Revit не разрешает привязку.</summary>
        public static List<Category> Categories(Document doc) =>
            SmIdOperations.SupportedCategories
                .Select(bic => Category.GetCategory(doc, bic))
                .Where(c => c != null && c.AllowsBoundParameters)
                .ToList();

        /// <summary>Что нужно сделать с параметром: названия категорий без привязки и нужна ли настройка групп.</summary>
        public static (List<string> missingCategories, bool needsVary, string error) ParameterState(Document doc)
        {
            ProjectParameterInfo existing = ProjectParameterOperations.FindByGuid(doc, ParameterGuid);
            if (existing == null)
            {
                bool nameTaken = ProjectParameterOperations.List(doc).Any(p => p.Name == ParameterName);
                return (Categories(doc).Select(c => c.Name).ToList(), true,
                    nameTaken ? $"В проекте есть параметр «{ParameterName}» с другим GUID. Удалите или переименуйте его." : null);
            }
            if (!existing.IsInstance)
                return (new List<string>(), false, $"Параметр «{ParameterName}» привязан к типу, нужен экземпляр (исправьте вручную).");
            var bound = new HashSet<ElementId>(existing.Binding.Categories.Cast<Category>().Select(c => c.Id));
            return (Categories(doc).Where(c => !bound.Contains(c.Id)).Select(c => c.Name).ToList(), !existing.Definition.VariesAcrossGroups, null);
        }

        /// <summary>Привязать параметр ко всем нужным категориям (существующие сохраняются) и разрешить разные значения в группах.</summary>
        public static void EnsureParameter(Document doc, Application app)
        {
            var state = ParameterState(doc);
            if (state.error != null) throw new InvalidOperationException(state.error);
            if (state.missingCategories.Count > 0)
            {
                if (!File.Exists(SharedParameterFilePath))
                    throw new FileNotFoundException("Не найден файл параметра SM: " + SharedParameterFilePath);
                AddSharedParametersResult added = SharedParameterOperations.Add(doc, app, new AddSharedParametersRequest
                {
                    FilePath = SharedParameterFilePath,
                    Parameters = new List<string> { ParameterGuid.ToString() },
                    Categories = Categories(doc).Select(SharedParameterOperations.BuiltInCategoryName).ToList(),
                    IsInstance = true,
                    ParameterGroup = "data",
                    DryRun = false,
                });
                AddSharedParameterItemResult item = added.Items.Single();
                if (!item.IsChange && item.Status != "already_bound")
                    throw new InvalidOperationException($"Параметр «{ParameterName}» не добавлен: {item.Message}");
            }

            var shared = SharedParameterElement.Lookup(doc, ParameterGuid)
                ?? throw new InvalidOperationException($"Параметр «{ParameterName}» не найден после привязки.");
            InternalDefinition definition = shared.GetDefinition();
            if (definition.VariesAcrossGroups) return;
            using (var t = ModelTransaction.Start(doc, "AerBIM: SM_ID в группах"))
            {
                definition.SetAllowVaryBetweenGroups(doc, true);
                t.Commit();
            }
        }

        public static string ValueOf(Element element) => element.get_Parameter(ParameterGuid)?.AsString() ?? "";

        // ---------- Владелец на элементе ----------

        public static string OwnerOf(Element element)
        {
            Schema schema = Schema.Lookup(OwnerSchemaId);
            if (schema == null) return null;
            Entity entity = element.GetEntity(schema);
            return entity.IsValid() ? entity.Get<string>("Owner") : null;
        }

        /// <summary>Вызывать внутри транзакции.</summary>
        public static void SetOwner(Element element)
        {
            Schema schema = Schema.Lookup(OwnerSchemaId) ?? BuildSchema(OwnerSchemaId, "AerBIMSmIdOwner", "Owner");
            var entity = new Entity(schema);
            entity.Set("Owner", element.UniqueId);
            element.SetEntity(entity);
        }

        // ---------- Проект ----------

        public static (SmIdProject project, ElementId storage) Read(Document doc)
        {
            Schema schema = Schema.Lookup(ProjectSchemaId);
            if (schema == null) return (new SmIdProject(), null);
            var entries = new FilteredElementCollector(doc).OfClass(typeof(DataStorage))
                .Select(s => (s.Id, entity: s.GetEntity(schema)))
                .Where(x => x.entity.IsValid()).Take(2).ToList();
            if (entries.Count == 0) return (new SmIdProject(), null);
            if (entries.Count > 1)
                throw new InvalidOperationException("В модели несколько хранилищ SM_ID. Передайте BIM-координатору ID: " +
                    string.Join(", ", entries.Select(x => RevitIds.IdOf(x.Id))) + ".");
            var project = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<SmIdProject>(entries[0].entity.Get<string>("Settings"))
                ?? new SmIdProject();
            return (project, entries[0].Id);
        }

        /// <summary>Элемент, доступ к которому нужен для записи настроек: хранилище или «Сведения о проекте» при создании.</summary>
        public static ElementId LockElement(Document doc, ElementId storage) =>
            storage ?? doc.ProjectInformation?.Id ?? throw new InvalidOperationException("В проекте недоступны сведения о проекте.");

        /// <summary>Вызывать внутри транзакции после <see cref="ModelEditAccess.Require"/>.</summary>
        public static void Save(Document doc, ElementId storageId, SmIdProject project)
        {
            Schema schema = Schema.Lookup(ProjectSchemaId) ?? BuildSchema(ProjectSchemaId, "AerBIMSmIdProject", "Settings");
            var storage = storageId == null ? DataStorage.Create(doc) : (DataStorage)doc.GetElement(storageId);
            var entity = new Entity(schema);
            entity.Set("Settings", new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(project));
            storage.SetEntity(entity);
            // Метка на «Сведениях о проекте» не даёт двум локальным копиям одновременно создать два хранилища.
            if (storageId == null) doc.ProjectInformation.SetEntity(entity);
        }

        private static Schema BuildSchema(Guid id, string name, string field)
        {
            var builder = new SchemaBuilder(id);
            builder.SetSchemaName(name);
            builder.SetReadAccessLevel(AccessLevel.Public);
            builder.SetWriteAccessLevel(AccessLevel.Public);
            builder.AddSimpleField(field, typeof(string));
            return builder.Finish();
        }

        /// <summary>Отпечаток модели: меняется при «Сохранить как» и отсоединении.</summary>
        public static string Fingerprint(Document doc)
        {
            if (doc.IsModelInCloud)
            {
                ModelPath cloud = doc.GetCloudModelPath();
                return $"cloud:{cloud.GetProjectGUID()}:{cloud.GetModelGUID()}";
            }
            if (doc.IsWorkshared && !doc.IsDetached && doc.GetWorksharingCentralModelPath() is ModelPath central)
                return ModelPathUtils.ConvertModelPathToUserVisiblePath(central).ToUpperInvariant();
            return (string.IsNullOrWhiteSpace(doc.PathName) ? doc.Title : doc.PathName).ToUpperInvariant();
        }
    }
}

#if UNITY_6000_7_OR_NEWER

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unity.Services.CloudCode.Authoring.Editor.Modules;
using System.Reflection;
using System.Xml.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.UnityLinker;
using UnityEngine;
using Assembly = System.Reflection.Assembly;

namespace Unity.Services.CloudCode.Authoring.Editor.SourceGenerator
{
    /// <summary>
    /// Generated Cloud Code and Cloud Behaviour clients read and write their data types with Newtonsoft, which reaches
    /// them only by reflection, so managed stripping removes the constructors and members it needs: of types from
    /// shared assemblies, which the clients use as they are, and of the framework collections and converters any data
    /// type uses. Preserves all of them for the Unity linker.
    /// </summary>
    class ClientTypeLinkXmlGenerator : IUnityLinkerProcessor
    {
        static readonly string s_LinkXmlPath = Path.GetFullPath(
            Path.Combine(Application.dataPath, "..", "Temp", "CloudCode", "ClientTypes.link.xml"));

        // The source generator's own rule for framework assemblies. Everything else, script assemblies and
        // precompiled plugins alike, is walked and preserved.
        static readonly HashSet<string> k_FrameworkAssemblyRoots =
            new HashSet<string>(StringComparer.Ordinal) { "System", "mscorlib", "netstandard", "Microsoft" };

        static readonly Type s_CollectionWrapper =
            typeof(JsonConvert).Assembly.GetType("Newtonsoft.Json.Utilities.CollectionWrapper`1", throwOnError: true);
        static readonly Type s_DictionaryWrapper =
            typeof(JsonConvert).Assembly.GetType("Newtonsoft.Json.Utilities.DictionaryWrapper`2", throwOnError: true);

        public int callbackOrder => 0;

        public string GenerateAdditionalLinkXmlFile(BuildReport report, UnityLinkerBuildPipelineData data)
        {
            var playerAssemblies = new HashSet<string>(
                ScriptProjects.Player().Select(project => project.Name),
                StringComparer.OrdinalIgnoreCase);
            var references = FindClientTypes(StaleManifestCleaner.BehaviourBindingManifestDirectory,
                StaleManifestCleaner.BehaviourModuleManifestDirectory, playerAssemblies);
            references.AddRange(FindClientTypes(StaleManifestCleaner.BindingManifestDirectory,
                StaleManifestCleaner.ModuleManifestDirectory, playerAssemblies));
            if (references.Count == 0)
                return null;

            var types = ExpandToSerializedTypes(references, UnityEngine.Assemblies.CurrentAssemblies.GetLoadedAssemblies().ToList());
            Directory.CreateDirectory(Path.GetDirectoryName(s_LinkXmlPath));
            CreateLinkXml(types).Save(s_LinkXmlPath);
            return s_LinkXmlPath;
        }

        /// <summary>
        /// The types that the player clients' bound Cloud classes exchange, as the manifests name them: their data
        /// types, and the types of their endpoints, state, events and projections, which can be framework types such
        /// as <c>Queue&lt;int&gt;</c>.
        /// </summary>
        /// <param name="playerAssemblies">Case-insensitive, as manifest file names can keep an assembly's old casing.</param>
        internal static List<ClientTypeReference> FindClientTypes(string bindingDirectory, string moduleDirectory,
            HashSet<string> playerAssemblies)
        {
            var found = new List<ClientTypeReference>();
            foreach (var bindingManifestPath in EnumerateManifests(bindingDirectory))
            {
                var fileName = Path.GetFileName(bindingManifestPath);
                var manifestName = fileName.Substring(0, fileName.Length - StaleManifestCleaner.ManifestExtension.Length);
                if (!playerAssemblies.TryGetValue(manifestName, out var client))
                    continue;

                var bindingManifest = ReadManifest<BindingManifest>(bindingManifestPath);
                if (bindingManifest?.CloudModule == null || bindingManifest.Bindings == null)
                    continue;

                var moduleManifest = ReadManifest<ModuleManifest>(Path.Combine(moduleDirectory,
                    bindingManifest.CloudModule + StaleManifestCleaner.ManifestExtension));
                if (moduleManifest?.ClassInfos == null)
                    continue;

                var boundClasses = new HashSet<string>(
                    bindingManifest.Bindings.Select(binding => binding?.CloudClass?.QualifiedName).Where(name => name != null),
                    StringComparer.Ordinal);

                foreach (var classInfo in moduleManifest.ClassInfos)
                {
                    if (classInfo?.TypeDef == null || !boundClasses.Contains(classInfo.TypeDef.QualifiedName))
                        continue;

                    found.AddRange((classInfo.UserDefinedTypes ?? new List<UserTypeEntry>())
                        .Where(type => type?.TypeDef != null && type.DeclaringAssembly != null)
                        .Select(type => new ClientTypeReference(client, classInfo.AssemblyName, type.TypeDef,
                            type.DeclaringAssembly)));
                    found.AddRange(ExchangedTypes(classInfo)
                        .Select(type => new ClientTypeReference(client, classInfo.AssemblyName, type)));
                }
            }

            return found;
        }

        static IEnumerable<TypeEntry> ExchangedTypes(ClassEntry classInfo)
        {
            // [CloudCodeService] parameters are injected on the server, never sent by the client.
            IEnumerable<TypeEntry> TypesOf(IEnumerable<MemberEntry> members)
                => (members ?? Enumerable.Empty<MemberEntry>()).Where(member => member?.IsService == false)
                .Select(member => member.Type);

            var endpoints = classInfo.Endpoints ?? new List<EndpointEntry>();
            var events = classInfo.Events ?? new List<EventEntry>();
            return TypesOf(classInfo.Fields)
                .Concat(TypesOf(classInfo.StatefulMembers))
                .Concat(endpoints.Select(endpoint => endpoint?.ReturnType))
                .Concat(endpoints.SelectMany(endpoint => TypesOf(endpoint?.Parameters)))
                .Concat(events.Select(@event => @event?.Type))
                .Concat(events.SelectMany(@event => TypesOf(@event?.Parameters)))
                .Concat((classInfo.Projections ?? new List<EndpointEntry>()).Select(projection => projection?.ReturnType))
                .Where(type => type != null);
        }

        /// <summary>
        /// Adds every type Newtonsoft reaches from <paramref name="references"/>: base classes, the types of the members
        /// it reads and writes, and the framework collections holding them, as its default contract resolver (the one
        /// the clients use) sees them. A data type that can't be found is kept as it is. Framework types keep the
        /// Editor's assembly name, which matches the players of the same Unity version.
        /// </summary>
        internal static List<PreservedType> ExpandToSerializedTypes(IReadOnlyList<ClientTypeReference> references,
            IReadOnlyList<Assembly> loadedAssemblies)
        {
            var found = new Dictionary<string, PreservedType>(StringComparer.Ordinal);
            var rootTypes = new List<Type>();
            foreach (var reference in references)
            {
                var type = ResolveType(reference.Type, SearchOrder(reference, loadedAssemblies));
                if (type != null)
                {
                    rootTypes.Add(type);
                    continue;
                }

                Debug.LogWarning($"[CloudCode] Could not find '{reference.MetadataName}' for '{reference.Client}', so " +
                    "the player may strip it or the types it uses.");
                if (reference.Assembly != null)
                {
                    var unresolved = new PreservedType(reference.Assembly, reference.MetadataName);
                    found.TryAdd(unresolved.Key, unresolved);
                }
            }

            bool IsUserType(Type candidate) => !IsFrameworkAssembly(candidate.Assembly.GetName().Name);

            foreach (var type in CollectSerializedTypes(rootTypes, IsUserType))
            {
                var clientType = new PreservedType(type.Assembly.GetName().Name, type.FullName);
                found.TryAdd(clientType.Key, clientType);
            }

            return Sorted(found.Values);
        }

        /// <summary>
        /// The user types, framework collections and converters reachable from <paramref name="roots"/>, as generic
        /// type definitions.
        /// </summary>
        internal static HashSet<Type> CollectSerializedTypes(IEnumerable<Type> roots, Func<Type, bool> isUserType)
        {
            var resolver = new DefaultContractResolver();
            var collected = new HashSet<Type>();
            var visited = new HashSet<Type>();
            var walkedShapes = new HashSet<string>();
            var pending = new Stack<Type>(roots);

            while (pending.Count > 0)
            {
                var type = pending.Pop();
                if (type == null || type.IsGenericParameter || !visited.Add(type))
                    continue;

                if (type.HasElementType)
                {
                    pending.Push(type.GetElementType());
                    continue;
                }

                // Collections, dictionaries and nullables carry their element types as generic arguments.
                var isConstructedGeneric = type.IsGenericType && !type.IsGenericTypeDefinition;

                // Everything collected is per generic definition, and a constructed generic only reaches types built
                // from its definition's declarations and its arguments' parts, so one instance per shape is enough.
                // This also stops a self-nesting type such as Node<T> { Node<List<T>> Child; }, which makes a new,
                // deeper type at every step. Revisit if this ever preserves closed generic instances.
                if (isConstructedGeneric && !walkedShapes.Add(Shape(type)))
                    continue;

                if (isConstructedGeneric)
                {
                    foreach (var argument in type.GetGenericArguments())
                        pending.Push(argument);
                }

                if (!isUserType(type))
                {
                    if (!type.IsGenericTypeDefinition)
                        AddFrameworkCollection(collected, resolver, type);
                    continue;
                }

                collected.Add(Definition(type));
                if (type.BaseType != null)
                    pending.Push(type.BaseType);

                // An open generic has no contract; its closed uses are walked where they appear.
                if (type.IsGenericTypeDefinition)
                    continue;

                if (!TryResolveContract(resolver, type, "The player keeps all of its member types.", out var contract))
                {
                    PushReflectedMemberTypes(collected, pending, type);
                    continue;
                }

                AddConverters(collected, contract);
                AddNamingStrategies(collected, type);
                PushSerializedMemberTypes(pending, contract);
            }

            return collected;
        }

        // Newtonsoft builds framework collections by reflection too, such as through Queue<T>(IEnumerable<T>), which
        // stripping removes even at Minimal, and wraps a HashSet<T> or a ConcurrentDictionary in a wrapper it also
        // creates by reflection. CreatedType is the class it builds, also for a member declared as an interface.
        static void AddFrameworkCollection(HashSet<Type> collected, DefaultContractResolver resolver, Type type)
        {
            if (!TryResolveContract(resolver, type, "The player keeps the whole type and Newtonsoft's collection wrappers.",
                out var contract))
            {
                collected.Add(Definition(type));
                collected.Add(s_CollectionWrapper);
                collected.Add(s_DictionaryWrapper);
                return;
            }

            switch (contract)
            {
                case JsonArrayContract _:
                    collected.Add(Definition(contract.CreatedType));
                    collected.Add(s_CollectionWrapper);
                    break;
                case JsonDictionaryContract _:
                    collected.Add(Definition(contract.CreatedType));
                    collected.Add(s_DictionaryWrapper);
                    break;
            }
        }

        static void PushSerializedMemberTypes(Stack<Type> pending, JsonContract contract)
        {
            switch (contract)
            {
                case JsonObjectContract objectContract:
                    foreach (var property in objectContract.Properties.Where(property => !property.Ignored))
                        pending.Push(property.PropertyType);
                    foreach (var parameter in objectContract.CreatorParameters)
                        pending.Push(parameter.PropertyType);
                    break;
                case JsonArrayContract arrayContract:
                    pending.Push(arrayContract.CollectionItemType);
                    break;
                case JsonDictionaryContract dictionaryContract:
                    pending.Push(dictionaryContract.DictionaryKeyType);
                    pending.Push(dictionaryContract.DictionaryValueType);
                    break;
            }
        }

        // Newtonsoft creates [JsonConverter] classes by reflection, through their parameterless constructors.
        static void AddConverters(HashSet<Type> collected, JsonContract contract)
        {
            var converters = new List<JsonConverter> { contract.Converter };
            if (contract is JsonContainerContract containerContract)
                converters.Add(containerContract.ItemConverter);
            if (contract is JsonObjectContract objectContract)
            {
                converters.AddRange(objectContract.Properties.Where(property => !property.Ignored)
                    .Concat(objectContract.CreatorParameters)
                    .SelectMany(property => new[] { property.Converter, property.ItemConverter }));
            }

            foreach (var converter in converters.Where(converter => converter != null))
                collected.Add(Definition(converter.GetType()));
        }

        // Newtonsoft resolves contracts lazily, so a type it can't serialize (two members with the same JSON name, a
        // converter it can't create) fails only when sent. Resolving one here mustn't fail the whole build for it.
        // Newtonsoft reports those as JsonException; anything else is unexpected and still fails the build.
        static bool TryResolveContract(DefaultContractResolver resolver, Type type, string kept, out JsonContract contract)
        {
            try
            {
                contract = resolver.ResolveContract(type);
                return true;
            }
            catch (JsonException e)
            {
                Debug.LogWarning($"[CloudCode] Newtonsoft can't serialize '{type}' ({e.Message}), so calls that send or " +
                    $"receive it will fail at runtime. {kept}");
                contract = null;
                return false;
            }
        }

        // Without a contract, keeps everything Newtonsoft could use instead: every field, property and constructor
        // parameter type, and every converter the attributes name. Fails the build if even that can't be read,
        // since a guess could strip something the player needs.
        static void PushReflectedMemberTypes(HashSet<Type> collected, Stack<Type> pending, Type type)
        {
            try
            {
                foreach (var field in type.GetFields(k_DeclaredMembers))
                    pending.Push(field.FieldType);
                foreach (var property in type.GetProperties(k_DeclaredMembers))
                    pending.Push(property.PropertyType);
                foreach (var parameter in Parameters(type))
                    pending.Push(parameter.ParameterType);

                var attributes = DeclaredAttributes(type);
                var created = attributes.SelectMany(ConverterTypes).Concat(attributes.SelectMany(NamingStrategyTypes));
                foreach (var createdType in created)
                    collected.Add(Definition(createdType));
            }
            catch (Exception e)
            {
                // BuildFailedException can't take both a message and the original, so log the original for its stack.
                Debug.LogException(e);
                throw new BuildFailedException(
                    $"[CloudCode] Could not read the members of '{type}' ({e.Message}), so the build can't tell which " +
                    "types the player needs to call Cloud Code with it.");
            }
        }

        // Read from attribute data so a converter that can't be created still gets named.
        static IEnumerable<Type> ConverterTypes(IList<CustomAttributeData> attributes)
        {
            foreach (var attribute in attributes)
            {
                if (attribute.AttributeType == typeof(JsonConverterAttribute)
                    && attribute.ConstructorArguments.FirstOrDefault().Value is Type converter)
                    yield return converter;

                foreach (var argument in attribute.NamedArguments)
                {
                    if (argument.MemberName == nameof(JsonPropertyAttribute.ItemConverterType)
                        && argument.TypedValue.Value is Type itemConverter)
                        yield return itemConverter;
                }
            }
        }

        // Newtonsoft creates the NamingStrategyType that [JsonObject], [JsonDictionary] or [JsonProperty] name by
        // reflection too. Contracts don't keep it, so it's read from the attributes.
        static void AddNamingStrategies(HashSet<Type> collected, Type type)
        {
            foreach (var strategy in DeclaredAttributes(type).SelectMany(NamingStrategyTypes))
                collected.Add(Definition(strategy));
        }

        static IEnumerable<Type> NamingStrategyTypes(IList<CustomAttributeData> attributes)
        {
            foreach (var argument in attributes.SelectMany(attribute => attribute.NamedArguments))
            {
                if (argument.MemberName == nameof(JsonPropertyAttribute.NamingStrategyType)
                    && argument.TypedValue.Value is Type strategy)
                    yield return strategy;
            }
        }

        const BindingFlags k_DeclaredMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.DeclaredOnly;

        // A type's own attributes and those of its declared fields, properties and constructor parameters.
        static List<IList<CustomAttributeData>> DeclaredAttributes(Type type)
        {
            var attributes = new List<IList<CustomAttributeData>> { type.GetCustomAttributesData() };
            attributes.AddRange(type.GetFields(k_DeclaredMembers).Select(f => f.GetCustomAttributesData()));
            attributes.AddRange(type.GetProperties(k_DeclaredMembers).Select(p => p.GetCustomAttributesData()));
            attributes.AddRange(Parameters(type).Select(p => p.GetCustomAttributesData()));
            return attributes;
        }

        static IEnumerable<ParameterInfo> Parameters(Type type) =>
            type.GetConstructors(k_DeclaredMembers).SelectMany(constructor => constructor.GetParameters());

        static bool IsFrameworkAssembly(string name) => k_FrameworkAssemblyRoots.Contains(name.Split('.')[0]);

        static Type Definition(Type type) => type.IsGenericType ? type.GetGenericTypeDefinition() : type;

        // A constructed generic's definition and the set of definitions and types its arguments are built from, so
        // Node<List<int>> and Node<List<List<int>>> share a shape while Node<HashSet<int>> doesn't.
        static string Shape(Type type)
        {
            var parts = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var argument in type.GetGenericArguments())
                AddShapeParts(parts, argument);
            return Name(Definition(type)) + "|" + string.Join("|", parts);
        }

        static void AddShapeParts(SortedSet<string> parts, Type type)
        {
            while (type.HasElementType)
                type = type.GetElementType();

            parts.Add(Name(Definition(type)));
            if (type.IsGenericType && !type.IsGenericTypeDefinition)
            {
                foreach (var argument in type.GetGenericArguments())
                    AddShapeParts(parts, argument);
            }
        }

        static string Name(Type type) => type.AssemblyQualifiedName ?? type.ToString();

        /// <summary>
        /// A <c>link.xml</c> that preserves each type whole. <c>ignoreIfMissing</c> keeps the linker from failing on an
        /// assembly that isn't in this build.
        /// </summary>
        internal static XDocument CreateLinkXml(IEnumerable<PreservedType> types)
            => new XDocument(new XElement("linker",
                types.GroupBy(type => type.Assembly).Select(assembly => new XElement("assembly",
                    new XAttribute("fullname", assembly.Key),
                    new XAttribute("ignoreIfMissing", "1"),
                    assembly.Select(type => new XElement("type",
                        new XAttribute("fullname", type.LinkXmlName),
                        new XAttribute("preserve", "all")))))));

        // The client assembly first, where the module's own types are generated, and never the Editor-only module
        // assembly, which declares the originals under the same names.
        static IEnumerable<Assembly> SearchOrder(ClientTypeReference reference, IReadOnlyList<Assembly> loadedAssemblies)
        {
            string NameOf(Assembly assembly) => assembly.GetName().Name;
            return loadedAssemblies.Where(assembly => NameOf(assembly) == reference.Client)
                .Concat(loadedAssemblies.Where(assembly => NameOf(assembly) != reference.Client
                    && NameOf(assembly) != reference.ModuleAssembly));
        }

        /// <summary>The closed type a manifest entry names, such as <c>Box&lt;int&gt;</c>, or null if it isn't loaded.</summary>
        static Type ResolveType(TypeEntry entry, IEnumerable<Assembly> searchOrder)
        {
            if (entry == null)
                return null;

            if (entry.ElementType != null)
            {
                var element = ResolveType(entry.ElementType, searchOrder);
                return element == null ? null : entry.ArrayRank > 1 ? element.MakeArrayType(entry.ArrayRank.Value) : element.MakeArrayType();
            }

            var name = MetadataName(entry);
            var definition = searchOrder.Select(assembly => assembly.GetType(name)).FirstOrDefault(type => type != null);
            if (definition == null || !definition.IsGenericTypeDefinition)
                return definition;

            var arguments = AllTypeArguments(entry).Select(argument => ResolveType(argument, searchOrder)).ToArray();
            if (arguments.Length != definition.GetGenericArguments().Length || arguments.Contains(null))
                return definition;

            try
            {
                return definition.MakeGenericType(arguments);
            }
            catch (ArgumentException)
            {
                return definition;
            }
        }

        // Reflection counts a nested type's containing types' arguments too, outermost first, while the manifest keeps
        // them on each containing type's entry.
        static IEnumerable<TypeEntry> AllTypeArguments(TypeEntry entry)
            => (entry.ContainingType == null ? Enumerable.Empty<TypeEntry>() : AllTypeArguments(entry.ContainingType))
            .Concat(entry.TypeArguments ?? Enumerable.Empty<TypeEntry>());

        static List<PreservedType> Sorted(IEnumerable<PreservedType> types)
            => types.OrderBy(type => type.Assembly, StringComparer.Ordinal)
            .ThenBy(type => type.MetadataName, StringComparer.Ordinal).ToList();

        static IEnumerable<string> EnumerateManifests(string directory)
        {
            try
            {
                return Directory.Exists(directory)
                    ? Directory.GetFiles(directory, "*" + StaleManifestCleaner.ManifestExtension)
                    : Array.Empty<string>();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"[CloudCode] Could not read the Cloud manifests in '{directory}', so the player may " +
                    $"strip data types their clients use: {e.Message}");
                return Array.Empty<string>();
            }
        }

        static T ReadManifest<T>(string path) where T : class
        {
            try
            {
                return File.Exists(path) ? JsonConvert.DeserializeObject<T>(File.ReadAllText(path)) : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                Debug.LogWarning($"[CloudCode] Could not read the Cloud manifest '{path}', so the player may strip data " +
                    $"types its client uses: {e.Message}");
                return null;
            }
        }

        // Reflection name: generic arity as `N, nested types after '+'.
        static string MetadataName(TypeEntry type)
        {
            var name = type.TypeArguments?.Count > 0 ? $"{type.Name}`{type.TypeArguments.Count}" : type.Name;
            if (type.ContainingType != null)
                return MetadataName(type.ContainingType) + "+" + name;
            return string.IsNullOrEmpty(type.Namespace) ? name : type.Namespace + "." + name;
        }

        /// <summary>A type a player client reads or writes, as its Cloud module's manifest names it.</summary>
        internal sealed class ClientTypeReference
        {
            public ClientTypeReference(string client, string moduleAssembly, TypeEntry type, string declaringAssembly = null)
            {
                Client = client;
                ModuleAssembly = moduleAssembly;
                Type = type;
                DeclaringAssembly = declaringAssembly;
            }

            public string Client { get; }
            public string ModuleAssembly { get; }
            public TypeEntry Type { get; }

            /// <summary>Known for the module's data types; null for the other types a client uses.</summary>
            public string DeclaringAssembly { get; }

            /// <summary>The assembly the client uses the type from: its own copy of a module type.</summary>
            public string Assembly => DeclaringAssembly == ModuleAssembly ? Client : DeclaringAssembly;

            public string MetadataName => ClientTypeLinkXmlGenerator.MetadataName(Type);
        }

        /// <summary>A data type to preserve, by assembly and reflection name.</summary>
        internal sealed class PreservedType
        {
            public PreservedType(string assembly, string metadataName)
            {
                Assembly = assembly;
                MetadataName = metadataName;
            }

            public string Assembly { get; }

            /// <summary>The reflection name, such as <c>Ns.Outer+Inner</c>.</summary>
            public string MetadataName { get; }

            /// <summary>The <c>link.xml</c> name, such as <c>Ns.Outer/Inner</c>.</summary>
            public string LinkXmlName => MetadataName.Replace('+', '/');

            internal string Key => Assembly + "|" + MetadataName;
        }

        internal sealed class BindingManifest
        {
            public string CloudModule { get; set; }
            public List<BindingEntry> Bindings { get; set; }
        }

        internal sealed class BindingEntry
        {
            public TypeEntry CloudClass { get; set; }
        }

        internal sealed class ModuleManifest
        {
            public List<ClassEntry> ClassInfos { get; set; }
        }

        internal sealed class ClassEntry
        {
            public TypeEntry TypeDef { get; set; }
            public string AssemblyName { get; set; }
            public List<UserTypeEntry> UserDefinedTypes { get; set; }
            public List<MemberEntry> Fields { get; set; }
            public List<MemberEntry> StatefulMembers { get; set; }
            public List<EndpointEntry> Endpoints { get; set; }
            public List<EventEntry> Events { get; set; }
            public List<EndpointEntry> Projections { get; set; }
        }

        internal sealed class EndpointEntry
        {
            public TypeEntry ReturnType { get; set; }
            public List<MemberEntry> Parameters { get; set; }
        }

        internal sealed class EventEntry
        {
            public TypeEntry Type { get; set; }
            public List<MemberEntry> Parameters { get; set; }
        }

        internal sealed class MemberEntry
        {
            public TypeEntry Type { get; set; }
            public bool IsService { get; set; }
        }

        internal sealed class UserTypeEntry
        {
            public TypeEntry TypeDef { get; set; }
            public string DeclaringAssembly { get; set; }
        }

        internal sealed class TypeEntry
        {
            public string Name { get; set; }
            public string Namespace { get; set; }
            public List<TypeEntry> TypeArguments { get; set; }
            public TypeEntry ContainingType { get; set; }
            public TypeEntry ElementType { get; set; }
            public int? ArrayRank { get; set; }
            public string QualifiedName { get; set; }
        }
    }
}

#endif

using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using WowUI.Compiler.Core;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace WowUI.PreviewHost;

/// <summary>
/// Locates the owning <c>.csproj</c> for a <c>.wowui</c> file, performs fast warm incremental
/// <c>dotnet build</c> invocations, caches shadow-copied assemblies in a timestamp-validated collectible
/// <see cref="AssemblyLoadContext"/> pool (zero file locks on Windows, O(1) metadata &amp; <see cref="StyleSheetCache"/> reuse),
/// discovers <see cref="WowPreviewAttribute"/> scenarios, and performs smart design-time DI and data hydration.
/// </summary>
internal sealed partial class PreviewAssemblyLoader
{
    private const int MaxCachedBundles = 16;

    private static readonly HashSet<string> SharedFrameworkAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "WowUI.Core",
        "WowUI.Reactive",
        "WowUI.Reactive.R3",
        "WowUI.Reactive.Rx",
        "WowUI.Mvvm",
        "WowUI.Style",
        "WowUI.Layout",
        "WowUI.Controls",
        "WowUI.Platform.Abstractions",
        "WowUI.Rendering.Abstractions",
        "WowUI.Rendering.Web",
        "WowUI.HotReload",
        "WowUI.Compiler.Core",
        "WowUI.DevTools",
        "WowUI.DevTools.Protocol",
        "R3",
        "System.Reactive",
        "CommunityToolkit.Mvvm",
        "SkiaSharp",
        "Sdcb.SimdCodecs.Abstractions",
        "Sdcb.SimdCodecs.Png",
        "Sdcb.SimdCodecs.Jpeg",
        "Sdcb.SimdCodecs.Webp",
        "Sdcb.SimdCodecs.Bmp",
        "Sdcb.SimdCodecs.Gif",
        "Sdcb.SimdCodecs.Qoi"
    };

    private static readonly HashSet<string> SeedableCollectionPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Options",
        "Items",
        "Tabs",
        "TabItems",
        "Columns",
        "DataSource",
        "Rows",
        "Data",
        "Points",
        "Values",
        "Series",
        "Nodes",
        "TreeData",
        "Steps",
        "Links",
        "Prompts",
        "Conversations",
        "Messages",
        "Thoughts",
        "Tags",
        "Actions",
        "Menus",
        "MenuItems",
        "Segments",
        "Panes",
        "Cards",
        "Entries",
        "Records",
        "Events",
        "Activities",
        "Metrics",
        "Breadcrumbs",
        "Chapters",
        "Groups"
    };

    private static readonly object BundleCacheGate = new();
    private static readonly List<CachedBundleSlot> BundleCache = new(MaxCachedBundles);

    [GeneratedRegex(@"^(?<file>.+?)\((?<line>\d+),(?<col>\d+)\):\s*(?<sev>error|warning)\s+(?<code>[A-Za-z]+\d+):\s*(?<msg>.+?)(?:\s+\[[^\]]+\])?$", RegexOptions.CultureInvariant)]
    private static partial Regex MsBuildDiagRegex();

    public sealed record ProjectInfo(
        string ProjectPath,
        string ProjectDirectory,
        string AssemblyName,
        string TargetFramework,
        string OutputAssemblyPath,
        bool IsMultiTargeted = false);

    public sealed record BuildResult(
        bool Succeeded,
        string? OutputAssemblyPath,
        IReadOnlyList<PreviewDiagnostic> Diagnostics,
        double ElapsedMs,
        string Summary);

    public sealed record DiscoveredScenario(
        PreviewScenarioInfo Info,
        Type? ComponentType,
        MethodInfo? FactoryMethod,
        IReadOnlyDictionary<string, object?>? PropertyOverrides = null,
        bool ApplyDesignTimeSampleContent = false);

    public sealed record DesignTimeAmbientServices(
        PortalOverlayManager? Overlays = null,
        FocusManager? Focus = null,
        RenderFramePipeline? Pipeline = null,
        LoadedPreviewBundle? Bundle = null,
        bool IsTopLevelTarget = false);

    private sealed class CachedBundleSlot
    {
        public required string NormalizedPath { get; init; }
        public required long DirectoryFingerprint { get; init; }
        public required SharedBundleCore Core { get; init; }
        public long LastAccessTick;
    }

    internal readonly record struct CachedPreviewFactory(
        Type HostType,
        MethodInfo Method,
        WowPreviewAttribute[] Attributes);

    internal readonly record struct CachedScopeStyleGenerator(
        Type TokenType,
        MethodInfo GenerateStylesMethod);

    internal readonly record struct CachedThemeRegistryEntry(
        MethodInfo Method,
        bool IsRegisterSheetsOnly,
        bool IsAdmSignature);

    internal sealed class BundleMetadataIndex
    {
        public Dictionary<string, Type> PrimaryComponentsByFullName { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Type> PrimaryComponentsBySimpleName { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Type> AllTypesByFullName { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Type> AllTypesByStrippedFullName { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Type> AllTypesBySimpleName { get; } = new(StringComparer.Ordinal);
        public List<CachedPreviewFactory> PreviewFactories { get; } = new();
        public Dictionary<ushort, CachedScopeStyleGenerator> ScopeStyleGenerators { get; } = new();
        public Dictionary<Type, Type> ConcreteServiceImplementations { get; } = new();
        public List<CachedThemeRegistryEntry> ThemeRegistries { get; } = new(5);
    }

    internal sealed class SharedBundleCore
    {
        private readonly object _indexGate = new();
        private CollectibleShadowLoadContext? _alc;
        private BundleMetadataIndex? _metadataIndex;
        private bool _siblingAssembliesPreloaded;
        private int _leaseCount;
        private bool _evicted;

        public SharedBundleCore(
            CollectibleShadowLoadContext alc,
            Assembly primaryAssembly,
            string assemblyPath,
            DateTime assemblyWriteUtc,
            StyleSheetCache? inheritedStyleCache = null)
        {
            _alc = alc;
            PrimaryAssembly = primaryAssembly;
            AssemblyPath = assemblyPath;
            AssemblyWriteUtc = assemblyWriteUtc;
            StyleCache = inheritedStyleCache ?? new StyleSheetCache();
        }

        public Assembly PrimaryAssembly { get; }
        public string AssemblyPath { get; }
        public DateTime AssemblyWriteUtc { get; }

        /// <summary>
        /// Bundle-scoped stylesheet cache shared across all sessions and keystrokes until the assembly is rebuilt.
        /// Eliminates redundant regeneration of 100+ AntDesign / 276+ ArcDesign stylesheets on tab switches and edits.
        /// </summary>
        public StyleSheetCache StyleCache { get; }

        public IEnumerable<Assembly> LoadedAssemblies => _alc?.Assemblies ?? [PrimaryAssembly];

        public LoadedPreviewBundle AcquireLease()
        {
            Interlocked.Increment(ref _leaseCount);
            return new LoadedPreviewBundle(this);
        }

        public void ReleaseLease()
        {
            if (Interlocked.Decrement(ref _leaseCount) <= 0 && _evicted)
            {
                UnloadCore();
            }
        }

        public void MarkEvicted()
        {
            _evicted = true;
            if (Volatile.Read(ref _leaseCount) <= 0)
            {
                UnloadCore();
            }
        }

        public void EnsureReferencedAssembliesLoaded()
        {
            if (_siblingAssembliesPreloaded || _alc is null) return;
            lock (_indexGate)
            {
                if (_siblingAssembliesPreloaded || _alc is null) return;
                _siblingAssembliesPreloaded = true;

                try
                {
                    var refs = PrimaryAssembly.GetReferencedAssemblies();
                    for (var i = 0; i < refs.Length; i++)
                    {
                        var name = refs[i].Name;
                        if (string.IsNullOrEmpty(name) || SharedFrameworkAssemblies.Contains(name))
                        {
                            continue;
                        }
                        if (name.StartsWith("System.", StringComparison.Ordinal) ||
                            string.Equals(name, "System", StringComparison.Ordinal) ||
                            string.Equals(name, "netstandard", StringComparison.Ordinal) ||
                            string.Equals(name, "mscorlib", StringComparison.Ordinal))
                        {
                            continue;
                        }
                        try
                        {
                            _alc.LoadFromAssemblyName(refs[i]);
                        }
                        catch
                        {
                            // Ignore optional or runtime-only references.
                        }
                    }

                    var dir = Path.GetDirectoryName(AssemblyPath);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    {
                        foreach (var dll in Directory.GetFiles(dir, "WowUI.*.dll", SearchOption.TopDirectoryOnly))
                        {
                            var simple = Path.GetFileNameWithoutExtension(dll);
                            if (string.IsNullOrEmpty(simple) || SharedFrameworkAssemblies.Contains(simple))
                            {
                                continue;
                            }
                            try
                            {
                                _alc.LoadFromAssemblyName(new AssemblyName(simple));
                            }
                            catch
                            {
                                // Ignore native/unmanaged or incompatible DLLs.
                            }
                        }
                    }
                }
                catch
                {
                    // Best-effort preload.
                }
            }
        }

        public BundleMetadataIndex GetMetadataIndex()
        {
            if (_metadataIndex is not null)
            {
                return _metadataIndex;
            }

            EnsureReferencedAssembliesLoaded();
            lock (_indexGate)
            {
                if (_metadataIndex is not null)
                {
                    return _metadataIndex;
                }

                _metadataIndex = BuildMetadataIndex(this);
                return _metadataIndex;
            }
        }

        private void UnloadCore()
        {
            var alc = Interlocked.Exchange(ref _alc, null);
            _metadataIndex = null;
            if (alc is not null)
            {
                try
                {
                    alc.Unload();
                }
                catch
                {
                    // Ignore best-effort unload exceptions.
                }
            }
        }
    }

    public sealed class LoadedPreviewBundle : IDisposable
    {
        private SharedBundleCore? _core;

        internal LoadedPreviewBundle(SharedBundleCore core)
        {
            _core = core;
        }

        public Assembly PrimaryAssembly => (_core ?? throw new ObjectDisposedException(nameof(LoadedPreviewBundle))).PrimaryAssembly;
        public string AssemblyPath => (_core ?? throw new ObjectDisposedException(nameof(LoadedPreviewBundle))).AssemblyPath;
        public DateTime AssemblyWriteUtc => (_core ?? throw new ObjectDisposedException(nameof(LoadedPreviewBundle))).AssemblyWriteUtc;
        public StyleSheetCache StyleCache => (_core ?? throw new ObjectDisposedException(nameof(LoadedPreviewBundle))).StyleCache;
        public IEnumerable<Assembly> LoadedAssemblies => _core?.LoadedAssemblies ?? Array.Empty<Assembly>();

        internal BundleMetadataIndex GetMetadataIndex()
            => (_core ?? throw new ObjectDisposedException(nameof(LoadedPreviewBundle))).GetMetadataIndex();

        public void EnsureReferencedAssembliesLoaded()
            => _core?.EnsureReferencedAssembliesLoaded();

        public bool SharesCoreWith(LoadedPreviewBundle? other)
            => _core is not null && other?._core is not null && ReferenceEquals(_core, other._core);

        public void Dispose()
        {
            var core = Interlocked.Exchange(ref _core, null);
            core?.ReleaseLease();
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long WriteTicks, byte[] PeBytes)> ShadowPeBytesCache =
        new(StringComparer.OrdinalIgnoreCase);

    internal sealed class CollectibleShadowLoadContext : AssemblyLoadContext
    {
        private readonly string _baseDirectory;
        private readonly AssemblyDependencyResolver? _dependencyResolver;
        private readonly Dictionary<string, Assembly> _loadedByName = new(StringComparer.OrdinalIgnoreCase);

        public CollectibleShadowLoadContext(string baseDirectory, string? primaryAssemblyPath = null)
            : base($"WowUIPreview-{Guid.NewGuid():N}", isCollectible: true)
        {
            _baseDirectory = baseDirectory;
            if (!string.IsNullOrEmpty(primaryAssemblyPath) && File.Exists(primaryAssemblyPath))
            {
                try
                {
                    _dependencyResolver = new AssemblyDependencyResolver(primaryAssemblyPath);
                }
                catch
                {
                    // .deps.json may be absent for lightweight class libraries.
                }
            }
        }

        public Assembly LoadFromShadowBytes(string dllPath)
        {
            var fullPath = Path.GetFullPath(dllPath);
            var ticks = File.GetLastWriteTimeUtc(fullPath).Ticks;
            byte[] bytes;
            if (ShadowPeBytesCache.TryGetValue(fullPath, out var cached) && cached.WriteTicks == ticks)
            {
                bytes = cached.PeBytes;
            }
            else
            {
                bytes = File.ReadAllBytes(fullPath);
                if (ShadowPeBytesCache.Count > 64)
                {
                    ShadowPeBytesCache.Clear();
                }
                ShadowPeBytesCache[fullPath] = (ticks, bytes);
            }

            using var peStream = new MemoryStream(bytes, writable: false);
            var asm = LoadFromStream(peStream);
            if (asm.GetName().Name is { } name)
            {
                _loadedByName[name] = asm;
            }
            return asm;
        }

        public Assembly LoadFromInMemoryPeBytes(byte[] peBytes)
        {
            using var peStream = new MemoryStream(peBytes, writable: false);
            var asm = LoadFromStream(peStream);
            if (asm.GetName().Name is { } name)
            {
                _loadedByName[name] = asm;
            }
            return asm;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var simpleName = assemblyName.Name;
            if (string.IsNullOrEmpty(simpleName))
            {
                return null;
            }

            // Share WowUI core runtime assemblies with Default ALC so `is WowComponent` and NodeArena identity match.
            if (SharedFrameworkAssemblies.Contains(simpleName))
            {
                return null;
            }

            if (_loadedByName.TryGetValue(simpleName, out var cached))
            {
                return cached;
            }

            var candidate = Path.Combine(_baseDirectory, simpleName + ".dll");
            if (File.Exists(candidate))
            {
                return LoadFromShadowBytes(candidate);
            }

            if (_dependencyResolver is not null)
            {
                try
                {
                    var resolvedPath = _dependencyResolver.ResolveAssemblyToPath(assemblyName);
                    if (!string.IsNullOrEmpty(resolvedPath) && File.Exists(resolvedPath))
                    {
                        return LoadFromShadowBytes(resolvedPath);
                    }
                }
                catch
                {
                    // Fall through to default ALC resolution.
                }
            }

            return null;
        }
    }

    private static BundleMetadataIndex BuildMetadataIndex(SharedBundleCore core)
    {
        var idx = new BundleMetadataIndex();

        // Index primary assembly components and [WowPreview] static factories once
        var primaryTypes = GetLoadableTypes(core.PrimaryAssembly);
        for (var i = 0; i < primaryTypes.Count; i++)
        {
            var t = primaryTypes[i];
            if (!t.IsAbstract && typeof(WowComponent).IsAssignableFrom(t))
            {
                if (!string.IsNullOrEmpty(t.FullName))
                {
                    idx.PrimaryComponentsByFullName.TryAdd(t.FullName, t);
                    idx.PrimaryComponentsByFullName.TryAdd(StripGenericArity(t.FullName), t);
                }
                idx.PrimaryComponentsBySimpleName.TryAdd(t.Name, t);
                idx.PrimaryComponentsBySimpleName.TryAdd(StripGenericArity(t.Name), t);
            }

            if (!t.ContainsGenericParameters)
            {
                try
                {
                    var methods = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    for (var mIdx = 0; mIdx < methods.Length; mIdx++)
                    {
                        var method = methods[mIdx];
                        if (method.ContainsGenericParameters || !typeof(WowComponent).IsAssignableFrom(method.ReturnType))
                        {
                            continue;
                        }

                        var attrs = method.GetCustomAttributes<WowPreviewAttribute>(inherit: false).ToArray();
                        if (attrs.Length == 0) continue;
                        if (!AllParametersOptionalOrEmpty(method.GetParameters())) continue;

                        idx.PreviewFactories.Add(new CachedPreviewFactory(t, method, attrs));
                    }
                }
                catch
                {
                    // Ignore non-reflectable types.
                }
            }
        }

        // Gather all loaded bundle assemblies + shared WowUI.* default-ALC assemblies once
        var allAssemblies = new List<Assembly>(16);
        var seenAsm = new HashSet<Assembly>(ReferenceEqualityComparer.Instance);
        foreach (var asm in core.LoadedAssemblies)
        {
            if (seenAsm.Add(asm)) allAssemblies.Add(asm);
        }
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var n = asm.GetName().Name;
            if (n is not null && n.StartsWith("WowUI.", StringComparison.OrdinalIgnoreCase) && seenAsm.Add(asm))
            {
                allAssemblies.Add(asm);
            }
        }

        for (var a = 0; a < allAssemblies.Count; a++)
        {
            var asm = allAssemblies[a];
            var types = GetLoadableTypes(asm);
            for (var i = 0; i < types.Count; i++)
            {
                var t = types[i];
                if (!string.IsNullOrEmpty(t.FullName))
                {
                    idx.AllTypesByFullName.TryAdd(t.FullName, t);
                    idx.AllTypesByStrippedFullName.TryAdd(StripGenericArity(t.FullName), t);
                }
                idx.AllTypesBySimpleName.TryAdd(StripGenericArity(t.Name), t);

                // Index component scoped stylesheet generators by ScopeId
                if (!t.IsAbstract && !t.ContainsGenericParameters && typeof(WowComponent).IsAssignableFrom(t))
                {
                    TryIndexComponentScopeGenerator(idx, t);
                }

                // Index concrete service implementations for design-time DI synthesis
                if (t.IsClass && !t.IsAbstract && !t.ContainsGenericParameters && !typeof(WowComponent).IsAssignableFrom(t) && !typeof(Exception).IsAssignableFrom(t))
                {
                    IndexConcreteServiceImplementations(idx, t);
                }
            }

            // Index library theme registries once per bundle (prefer RegisterAllSheets to avoid redundant ResolveTree passes)
            TryIndexLibraryThemeRegistry(idx, asm, "WowUI.AntDesign.AntdFullThemeRegistry", "RegisterAllSheets", "ApplyFullTheme");
            TryIndexLibraryThemeRegistry(idx, asm, "WowUI.ArcDesign.ArcFullThemeRegistry", "RegisterAllSheets", "ApplyFullTheme");
            TryIndexLibraryThemeRegistry(idx, asm, "WowUI.AntDesign.X.XThemeRegistry", null, "ApplyTheme");
            TryIndexLibraryThemeRegistry(idx, asm, "WowUI.AntDesign.Web3.Web3ThemeRegistry", null, "ApplyWeb3Theme");
            TryIndexAdmThemeRegistry(idx, asm);
        }

        return idx;
    }

    private static void TryIndexComponentScopeGenerator(BundleMetadataIndex idx, Type componentType)
    {
        try
        {
            var styleKeyField = componentType.GetField("StyleKey", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (styleKeyField is null || styleKeyField.FieldType != typeof(ComponentStyleKey))
            {
                return;
            }

            var styleKey = (ComponentStyleKey)styleKeyField.GetValue(null)!;
            if (styleKey.ScopeId == 0 || idx.ScopeStyleGenerators.ContainsKey(styleKey.ScopeId))
            {
                return;
            }

            var methods = componentType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            for (var m = 0; m < methods.Length; m++)
            {
                var method = methods[m];
                if (string.Equals(method.Name, "GenerateStyles", StringComparison.Ordinal) &&
                    method.GetParameters().Length == 1 &&
                    method.ReturnType == typeof(ResolvedStyleSheet))
                {
                    var tokenType = UnwrapByRef(method.GetParameters()[0].ParameterType);
                    idx.ScopeStyleGenerators[styleKey.ScopeId] = new CachedScopeStyleGenerator(tokenType, method);
                    return;
                }
            }
        }
        catch
        {
            // Ignore static initializer failures on unrelated types.
        }
    }

    private static void IndexConcreteServiceImplementations(BundleMetadataIndex idx, Type concreteType)
    {
        try
        {
            if (concreteType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Length == 0)
            {
                return;
            }

            var interfaces = concreteType.GetInterfaces();
            for (var i = 0; i < interfaces.Length; i++)
            {
                var iface = interfaces[i];
                if (iface == typeof(IDisposable) || iface == typeof(IAsyncDisposable) ||
                    (iface.Namespace is not null && iface.Namespace.StartsWith("System", StringComparison.Ordinal)))
                {
                    continue;
                }

                if (!idx.ConcreteServiceImplementations.TryGetValue(iface, out var existing) ||
                    ScoreServiceImplementation(concreteType) > ScoreServiceImplementation(existing))
                {
                    idx.ConcreteServiceImplementations[iface] = concreteType;
                }
            }

            var baseType = concreteType.BaseType;
            while (baseType is not null && baseType != typeof(object))
            {
                if (baseType.IsAbstract)
                {
                    if (!idx.ConcreteServiceImplementations.TryGetValue(baseType, out var existing) ||
                        ScoreServiceImplementation(concreteType) > ScoreServiceImplementation(existing))
                    {
                        idx.ConcreteServiceImplementations[baseType] = concreteType;
                    }
                }
                baseType = baseType.BaseType;
            }
        }
        catch
        {
            // Ignore non-inspectable types.
        }
    }

    private static int ScoreServiceImplementation(Type candidate)
    {
        var score = 0;
        var name = candidate.Name;
        if (name.Contains("Headless", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("InMemory", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Mock", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Preview", StringComparison.OrdinalIgnoreCase))
        {
            score += 50;
        }
        else if (name.Contains("Default", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("Null", StringComparison.OrdinalIgnoreCase))
        {
            score += 30;
        }

        if (FindBestDefaultConstructor(candidate) is not null)
        {
            score += 20;
        }

        return score;
    }

    private static void TryIndexLibraryThemeRegistry(
        BundleMetadataIndex idx,
        Assembly asm,
        string registryFullName,
        string? registerSheetsMethodName,
        string applyThemeMethodName)
    {
        var regType = asm.GetType(registryFullName, throwOnError: false);
        if (regType is null) return;

        var methods = regType.GetMethods(BindingFlags.Public | BindingFlags.Static);
        if (!string.IsNullOrEmpty(registerSheetsMethodName))
        {
            for (var i = 0; i < methods.Length; i++)
            {
                var m = methods[i];
                if (!string.Equals(m.Name, registerSheetsMethodName, StringComparison.Ordinal)) continue;
                var ps = m.GetParameters();
                if (ps.Length >= 3 &&
                    ps[0].ParameterType == typeof(NodeArena) &&
                    UnwrapByRef(ps[1].ParameterType) == typeof(ResolvedTheme) &&
                    ps[2].ParameterType == typeof(StyleSheetCache))
                {
                    idx.ThemeRegistries.Add(new CachedThemeRegistryEntry(m, IsRegisterSheetsOnly: true, IsAdmSignature: false));
                    return;
                }
            }
        }

        for (var i = 0; i < methods.Length; i++)
        {
            var m = methods[i];
            if (!string.Equals(m.Name, applyThemeMethodName, StringComparison.Ordinal)) continue;
            var ps = m.GetParameters();
            if (ps.Length >= 4 &&
                ps[0].ParameterType == typeof(NodeArena) &&
                ps[1].ParameterType == typeof(NodeId) &&
                UnwrapByRef(ps[2].ParameterType) == typeof(ResolvedTheme) &&
                ps[3].ParameterType == typeof(StyleSheetCache))
            {
                idx.ThemeRegistries.Add(new CachedThemeRegistryEntry(m, IsRegisterSheetsOnly: false, IsAdmSignature: false));
                return;
            }
        }
    }

    private static void TryIndexAdmThemeRegistry(BundleMetadataIndex idx, Assembly asm)
    {
        var regType = asm.GetType("WowUI.AntDesign.Mobile.AdmThemeRegistry", throwOnError: false);
        if (regType is null) return;

        var methods = regType.GetMethods(BindingFlags.Public | BindingFlags.Static);
        for (var i = 0; i < methods.Length; i++)
        {
            var m = methods[i];
            if (!string.Equals(m.Name, "RegisterAllWowUiSheets", StringComparison.Ordinal)) continue;
            var ps = m.GetParameters();
            if (ps.Length >= 3 &&
                ps[0].ParameterType == typeof(NodeArena) &&
                UnwrapByRef(ps[1].ParameterType) == typeof(ResolvedTheme) &&
                ps[2].ParameterType == typeof(StyleSheetCache))
            {
                idx.ThemeRegistries.Add(new CachedThemeRegistryEntry(m, IsRegisterSheetsOnly: true, IsAdmSignature: true));
                return;
            }
        }
    }

    public static ProjectInfo? TryFindOwningProject(string wowuiFilePath)
    {
        if (string.IsNullOrWhiteSpace(wowuiFilePath)) return null;

        string? dir;
        try
        {
            dir = Path.GetDirectoryName(Path.GetFullPath(wowuiFilePath));
        }
        catch
        {
            return null;
        }

        while (!string.IsNullOrEmpty(dir))
        {
            try
            {
                var projects = Directory.GetFiles(dir, "*.csproj", SearchOption.TopDirectoryOnly);
                if (projects.Length > 0)
                {
                    Array.Sort(projects, StringComparer.OrdinalIgnoreCase);
                    return ParseProjectInfo(projects[0]);
                }
            }
            catch
            {
                return null;
            }

            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }

    private static ProjectInfo ParseProjectInfo(string csprojPath)
    {
        var projectDir = Path.GetDirectoryName(csprojPath) ?? ".";
        var assemblyName = Path.GetFileNameWithoutExtension(csprojPath);
        var tfm = "net11.0";
        var isMultiTargeted = false;

        try
        {
            var doc = XDocument.Load(csprojPath);
            var asmEl = doc.Descendants().FirstOrDefault(static e => e.Name.LocalName == "AssemblyName" && !string.IsNullOrWhiteSpace(e.Value));
            if (asmEl is not null && !asmEl.Value.Contains('$', StringComparison.Ordinal))
            {
                assemblyName = asmEl.Value.Trim();
            }

            var tfmEl = doc.Descendants().FirstOrDefault(static e => e.Name.LocalName == "TargetFramework" && !string.IsNullOrWhiteSpace(e.Value));
            if (tfmEl is not null && !tfmEl.Value.Contains('$', StringComparison.Ordinal))
            {
                tfm = tfmEl.Value.Trim();
            }
            else
            {
                var tfmsEl = doc.Descendants().FirstOrDefault(static e => e.Name.LocalName == "TargetFrameworks" && !string.IsNullOrWhiteSpace(e.Value));
                if (tfmsEl is not null)
                {
                    var rawVal = tfmsEl.Value;
                    var parts = rawVal.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Where(static p => !p.Contains('$', StringComparison.Ordinal))
                        .ToArray();
                    isMultiTargeted = parts.Length > 1 || rawVal.Contains(';', StringComparison.Ordinal);

                    // Prefer plain cross-platform net* TFM first, then net*-windows* on Windows, then any net* TFM
                    var plainNet = parts.FirstOrDefault(static p => p.StartsWith("net", StringComparison.OrdinalIgnoreCase) && !p.Contains('-', StringComparison.Ordinal));
                    var winNet = OperatingSystem.IsWindows()
                        ? parts.FirstOrDefault(static p => p.StartsWith("net", StringComparison.OrdinalIgnoreCase) && p.Contains("-windows", StringComparison.OrdinalIgnoreCase))
                        : null;
                    var anyNet = parts.FirstOrDefault(static p => p.StartsWith("net", StringComparison.OrdinalIgnoreCase));
                    tfm = plainNet ?? winNet ?? anyNet ?? tfm;
                }
            }
        }
        catch
        {
            // Keep sensible defaults when csproj XML is temporarily incomplete while editing.
        }

        var outputDll = ResolveExistingOrDefaultOutputDll(projectDir, assemblyName, tfm);
        return new ProjectInfo(csprojPath, projectDir, assemblyName, tfm, outputDll, isMultiTargeted);
    }

    public static string ResolveExistingOrDefaultOutputDll(string projectDir, string assemblyName, string tfm)
    {
        var debugDefault = Path.Combine(projectDir, "bin", "Debug", tfm, assemblyName + ".dll");
        var releaseDefault = Path.Combine(projectDir, "bin", "Release", tfm, assemblyName + ".dll");
        var hasDebug = File.Exists(debugDefault);
        var hasRelease = File.Exists(releaseDefault);

        if (hasDebug && hasRelease)
        {
            return File.GetLastWriteTimeUtc(releaseDefault) > File.GetLastWriteTimeUtc(debugDefault)
                ? releaseDefault
                : debugDefault;
        }
        if (hasDebug)
        {
            return debugDefault;
        }
        if (hasRelease)
        {
            return releaseDefault;
        }

        string? newestCandidate = null;
        var newestWriteUtc = DateTime.MinValue;
        foreach (var cfg in new[] { "Debug", "Release" })
        {
            var cfgBin = Path.Combine(projectDir, "bin", cfg);
            if (!Directory.Exists(cfgBin))
            {
                continue;
            }

            try
            {
                foreach (var file in Directory.GetFiles(cfgBin, assemblyName + ".dll", SearchOption.AllDirectories))
                {
                    // Skip incompatible Android/iOS/browser-wasm TFM outputs so desktop PreviewHost never loads Mono.Android/Xamarin.iOS assemblies
                    if (file.Contains("-android", StringComparison.OrdinalIgnoreCase) ||
                        file.Contains("-ios", StringComparison.OrdinalIgnoreCase) ||
                        file.Contains("-maccatalyst", StringComparison.OrdinalIgnoreCase) ||
                        file.Contains("browser-wasm", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var writeUtc = File.GetLastWriteTimeUtc(file);
                    if (newestCandidate is null || writeUtc > newestWriteUtc)
                    {
                        newestCandidate = file;
                        newestWriteUtc = writeUtc;
                    }
                }
            }
            catch
            {
                // Ignore IO errors.
            }
        }

        return newestCandidate ?? debugDefault;
    }

    public static async Task<BuildResult> BuildProjectAsync(ProjectInfo project, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var existingDll = ResolveExistingOrDefaultOutputDll(project.ProjectDirectory, project.AssemblyName, project.TargetFramework);
        var canTryFastNoDeps = File.Exists(existingDll);

        int exitCode;
        string output;

        if (canTryFastNoDeps)
        {
            // Fast path: reuse warm MSBuild/VBCSCompiler server nodes, skip upstream project graph evaluation, and skip lint analyzers
            (exitCode, output) = await RunDotnetBuildAsync(project, noRestore: true, noDependencies: true, ct).ConfigureAwait(false);
            if (exitCode != 0 && !ct.IsCancellationRequested)
            {
                // Retry with project dependencies if a sibling referenced project changed or was missing
                var hasPureSyntaxOrTypeErrorInCurrentProject = ParseMsBuildDiagnostics(output)
                    .Any(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase) &&
                              !string.IsNullOrEmpty(d.FilePath) &&
                              d.FilePath.StartsWith(project.ProjectDirectory, StringComparison.OrdinalIgnoreCase) &&
                              !string.Equals(d.Code, "CS0006", StringComparison.OrdinalIgnoreCase));
                if (!hasPureSyntaxOrTypeErrorInCurrentProject)
                {
                    (exitCode, output) = await RunDotnetBuildAsync(project, noRestore: true, noDependencies: false, ct).ConfigureAwait(false);
                }
            }
        }
        else
        {
            (exitCode, output) = await RunDotnetBuildAsync(project, noRestore: true, noDependencies: false, ct).ConfigureAwait(false);
        }

        if (exitCode != 0 && output.Contains("NETSDK1004", StringComparison.OrdinalIgnoreCase))
        {
            (exitCode, output) = await RunDotnetBuildAsync(project, noRestore: false, noDependencies: false, ct).ConfigureAwait(false);
        }

        sw.Stop();
        var diagnostics = ParseMsBuildDiagnostics(output);
        var dllPath = ResolveExistingOrDefaultOutputDll(project.ProjectDirectory, project.AssemblyName, project.TargetFramework);
        var succeeded = exitCode == 0 && File.Exists(dllPath);
        if (!succeeded && diagnostics.Count == 0)
        {
            var firstErrorLine = output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(static l => l.Contains("error ", StringComparison.OrdinalIgnoreCase))
                ?? $"dotnet build exited with code {exitCode}.";
            diagnostics.Add(new PreviewDiagnostic("BUILD", firstErrorLine, "error", project.ProjectPath, 1, 1));
        }

        return new BuildResult(
            succeeded,
            succeeded ? dllPath : null,
            diagnostics,
            sw.Elapsed.TotalMilliseconds,
            succeeded
                ? $"Built {project.AssemblyName} in {sw.Elapsed.TotalMilliseconds:0} ms"
                : $"Build failed ({diagnostics.Count} diagnostic(s))");
    }

    private static async Task<(int ExitCode, string Output)> RunDotnetBuildAsync(
        ProjectInfo project,
        bool noRestore,
        bool noDependencies,
        CancellationToken ct)
    {
        var flags = new List<string>(12)
        {
            "build",
            $"\"{project.ProjectPath}\"",
            "-c",
            "Debug",
            "-nologo",
            "-v:minimal",
            "-p:RunAnalyzers=false",
            "-p:RunAnalyzersDuringBuild=false"
        };

        if (noRestore) flags.Add("--no-restore");
        if (noDependencies) flags.Add("--no-dependencies");

        if (!string.IsNullOrWhiteSpace(project.TargetFramework))
        {
            if (project.IsMultiTargeted)
            {
                flags.Add("-f");
                flags.Add(project.TargetFramework);
            }

            if (!project.TargetFramework.Contains('-', StringComparison.Ordinal))
            {
                flags.Add("-p:EnableAndroidTarget=false");
                flags.Add("-p:EnableIosTarget=false");
                flags.Add("-p:EnableMobileTargets=false");
                flags.Add("-p:EnableWasmTarget=false");
            }
        }

        var psi = new ProcessStartInfo("dotnet", string.Join(' ', flags))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = project.ProjectDirectory
        };

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return (-1, "Failed to launch 'dotnet build'.");
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        var combined = (await stdoutTask.ConfigureAwait(false)) + "\n" + (await stderrTask.ConfigureAwait(false));
        return (proc.ExitCode, combined);
    }

    private static List<PreviewDiagnostic> ParseMsBuildDiagnostics(string output)
    {
        var list = new List<PreviewDiagnostic>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < lines.Length; i++)
        {
            var m = MsBuildDiagRegex().Match(lines[i].Trim());
            if (!m.Success) continue;
            var file = m.Groups["file"].Value.Trim();
            var line = int.TryParse(m.Groups["line"].Value, out var l) ? l : 1;
            var col = int.TryParse(m.Groups["col"].Value, out var c) ? c : 1;
            var sev = m.Groups["sev"].Value.ToLowerInvariant();
            var code = m.Groups["code"].Value;
            var msg = m.Groups["msg"].Value.Trim();
            var key = $"{file}:{line}:{col}:{code}:{msg}";
            if (seen.Add(key))
            {
                list.Add(new PreviewDiagnostic(code, msg, sev, file, line, col));
            }
        }
        return list;
    }

    /// <summary>
    /// Wraps an in-memory Roslyn hot-compiled PE image inside a collectible shadow <see cref="AssemblyLoadContext"/>
    /// resolving dependencies against <paramref name="baseDirectory"/> and <paramref name="referenceAssemblyPath"/>,
    /// while carrying forward <paramref name="inheritedStyleCache"/> so library stylesheets stay 100% warm.
    /// </summary>
    public static LoadedPreviewBundle LoadInMemoryBundle(
        byte[] peBytes,
        string baseDirectory,
        string? referenceAssemblyPath = null,
        StyleSheetCache? inheritedStyleCache = null)
    {
        var effectiveDir = Directory.Exists(baseDirectory) ? baseDirectory : AppContext.BaseDirectory;
        var alc = new CollectibleShadowLoadContext(effectiveDir, referenceAssemblyPath);
        var primary = alc.LoadFromInMemoryPeBytes(peBytes);
        var core = new SharedBundleCore(
            alc,
            primary,
            referenceAssemblyPath ?? Path.Combine(effectiveDir, (primary.GetName().Name ?? "InMemoryPreview") + ".dll"),
            DateTime.UtcNow,
            inheritedStyleCache);
        var lease = core.AcquireLease();
        // Mark transient so releasing the last session lease unloads the hot-compiled collectible ALC immediately.
        core.MarkEvicted();
        return lease;
    }

    public static LoadedPreviewBundle LoadBundle(string assemblyPath)
    {
        var normalizedPath = Path.GetFullPath(assemblyPath);
        var baseDir = Path.GetDirectoryName(normalizedPath) ?? ".";
        var fingerprint = ComputeDirectoryDllFingerprint(normalizedPath, baseDir);

        lock (BundleCacheGate)
        {
            for (var i = 0; i < BundleCache.Count; i++)
            {
                var slot = BundleCache[i];
                if (string.Equals(slot.NormalizedPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (slot.DirectoryFingerprint == fingerprint)
                    {
                        slot.LastAccessTick = Stopwatch.GetTimestamp();
                        return slot.Core.AcquireLease();
                    }

                    // Assembly or sibling dependency changed on disk: evict stale bundle
                    BundleCache.RemoveAt(i);
                    slot.Core.MarkEvicted();
                    break;
                }
            }
        }

        var alc = new CollectibleShadowLoadContext(baseDir, normalizedPath);
        var writeUtc = File.GetLastWriteTimeUtc(normalizedPath);
        var primary = alc.LoadFromShadowBytes(normalizedPath);
        var newCore = new SharedBundleCore(alc, primary, normalizedPath, writeUtc);

        lock (BundleCacheGate)
        {
            // Double-check if another thread inserted the exact same fingerprint concurrently
            for (var i = 0; i < BundleCache.Count; i++)
            {
                var slot = BundleCache[i];
                if (string.Equals(slot.NormalizedPath, normalizedPath, StringComparison.OrdinalIgnoreCase) &&
                    slot.DirectoryFingerprint == fingerprint)
                {
                    newCore.MarkEvicted();
                    slot.LastAccessTick = Stopwatch.GetTimestamp();
                    return slot.Core.AcquireLease();
                }
            }

            while (BundleCache.Count >= MaxCachedBundles)
            {
                var oldestIdx = 0;
                for (var i = 1; i < BundleCache.Count; i++)
                {
                    if (BundleCache[i].LastAccessTick < BundleCache[oldestIdx].LastAccessTick)
                    {
                        oldestIdx = i;
                    }
                }
                var evicted = BundleCache[oldestIdx];
                BundleCache.RemoveAt(oldestIdx);
                evicted.Core.MarkEvicted();
            }

            var lease = newCore.AcquireLease();
            BundleCache.Add(new CachedBundleSlot
            {
                NormalizedPath = normalizedPath,
                DirectoryFingerprint = fingerprint,
                Core = newCore,
                LastAccessTick = Stopwatch.GetTimestamp()
            });
            return lease;
        }
    }

    private static long ComputeDirectoryDllFingerprint(string primaryDllPath, string baseDir)
    {
        var hc = new HashCode();
        try
        {
            var primaryInfo = new FileInfo(primaryDllPath);
            hc.Add(primaryInfo.LastWriteTimeUtc.Ticks);
            hc.Add(primaryInfo.Length);

            var dirInfo = new DirectoryInfo(baseDir);
            if (dirInfo.Exists)
            {
                foreach (var fi in dirInfo.EnumerateFiles("*.dll", SearchOption.TopDirectoryOnly))
                {
                    hc.Add(fi.Name, StringComparer.OrdinalIgnoreCase);
                    hc.Add(fi.LastWriteTimeUtc.Ticks);
                    hc.Add(fi.Length);
                }
            }
        }
        catch
        {
            hc.Add(File.GetLastWriteTimeUtc(primaryDllPath).Ticks);
        }

        return ((long)hc.ToHashCode() << 32) | (uint)File.GetLastWriteTimeUtc(primaryDllPath).GetHashCode();
    }

    public static Type? ResolveTypeByName(
        LoadedPreviewBundle bundle,
        string typeName,
        string? currentNamespace,
        IReadOnlyList<string>? usings)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return null;
        var index = bundle.GetMetadataIndex();

        var trimmed = typeName.Trim();
        if (index.AllTypesByFullName.TryGetValue(trimmed, out var directExact))
        {
            return directExact;
        }

        if (!trimmed.Contains('.', StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(currentNamespace))
            {
                var nsCandidate = $"{currentNamespace}.{trimmed}";
                if (index.AllTypesByFullName.TryGetValue(nsCandidate, out var nsExact) ||
                    index.AllTypesByStrippedFullName.TryGetValue(nsCandidate, out nsExact))
                {
                    return nsExact;
                }
            }

            if (usings is not null)
            {
                for (var i = 0; i < usings.Count; i++)
                {
                    var u = usings[i].Trim();
                    if (string.IsNullOrEmpty(u) || u.Contains('=', StringComparison.Ordinal)) continue;
                    var uCandidate = $"{u}.{trimmed}";
                    if (index.AllTypesByFullName.TryGetValue(uCandidate, out var uExact) ||
                        index.AllTypesByStrippedFullName.TryGetValue(uCandidate, out uExact))
                    {
                        return uExact;
                    }
                }
            }

            if (index.AllTypesBySimpleName.TryGetValue(trimmed, out var bySimple))
            {
                return bySimple;
            }
        }
        else
        {
            if (index.AllTypesByStrippedFullName.TryGetValue(trimmed, out var strippedExact))
            {
                return strippedExact;
            }

            var simpleTarget = trimmed[(trimmed.LastIndexOf('.') + 1)..];
            if (index.AllTypesBySimpleName.TryGetValue(simpleTarget, out var bySimple))
            {
                return bySimple;
            }
        }

        return null;
    }

    public static Type? ResolveComponentType(LoadedPreviewBundle bundle, WowUiDocument doc, string filePath)
    {
        var index = bundle.GetMetadataIndex();
        var fullName = string.IsNullOrWhiteSpace(doc.Namespace)
            ? doc.ComponentName
            : $"{doc.Namespace}.{doc.ComponentName}";

        if (index.PrimaryComponentsByFullName.TryGetValue(fullName, out var exact))
        {
            return exact;
        }

        if (!string.IsNullOrEmpty(doc.ComponentName) &&
            index.PrimaryComponentsBySimpleName.TryGetValue(doc.ComponentName, out var bySimple))
        {
            return bySimple;
        }

        var fileStem = Path.GetFileNameWithoutExtension(filePath);
        if (!string.IsNullOrEmpty(fileStem) &&
            index.PrimaryComponentsBySimpleName.TryGetValue(fileStem, out var byStem))
        {
            return byStem;
        }

        return null;
    }

    private static string StripGenericArity(string? name)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;
        var tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }

    public static List<DiscoveredScenario> DiscoverScenarios(LoadedPreviewBundle bundle, Type? targetComponentType)
    {
        var scenarios = new List<DiscoveredScenario>();
        if (targetComponentType is null)
        {
            return scenarios;
        }

        var concreteType = CloseGenericComponentType(targetComponentType);
        var displayName = StripGenericArity(targetComponentType.Name);

        // 1. Class-level [WowPreview] attributes on the component itself
        var classAttrs = targetComponentType.GetCustomAttributes<WowPreviewAttribute>(inherit: false).ToArray();
        for (var i = 0; i < classAttrs.Length; i++)
        {
            var a = classAttrs[i];
            var name = !string.IsNullOrWhiteSpace(a.Name) ? a.Name! : $"Preset #{i + 1}";
            scenarios.Add(new DiscoveredScenario(
                new PreviewScenarioInfo(
                    Id: $"class:{i}",
                    Name: name,
                    Kind: "classAttribute",
                    Width: a.Width,
                    Height: a.Height,
                    Theme: a.Theme,
                    PrimaryColor: a.PrimaryColor),
                concreteType ?? targetComponentType,
                FactoryMethod: null));
        }

        // 2. Pre-indexed static [WowPreview] factory methods across the primary assembly (O(factories) instead of O(all types * methods))
        var factories = bundle.GetMetadataIndex().PreviewFactories;
        for (var fIdx = 0; fIdx < factories.Count; fIdx++)
        {
            var entry = factories[fIdx];
            for (var aIdx = 0; aIdx < entry.Attributes.Length; aIdx++)
            {
                var a = entry.Attributes[aIdx];
                var matchesTarget =
                    entry.HostType == targetComponentType
                    || a.TargetComponent == targetComponentType
                    || (a.TargetComponent is null && entry.Method.ReturnType == targetComponentType);
                if (!matchesTarget) continue;

                var name = !string.IsNullOrWhiteSpace(a.Name) ? a.Name! : entry.Method.Name;
                scenarios.Add(new DiscoveredScenario(
                    new PreviewScenarioInfo(
                        Id: $"factory:{entry.HostType.FullName}.{entry.Method.Name}:{aIdx}",
                        Name: name,
                        Kind: "factoryMethod",
                        Width: a.Width,
                        Height: a.Height,
                        Theme: a.Theme,
                        PrimaryColor: a.PrimaryColor),
                    concreteType ?? targetComponentType,
                    entry.Method));
            }
        }

        var hasExplicitPreviewAttrs = scenarios.Count > 0;

        // 3. Always offer the zero-config default scenario when constructible (direct or via design-time DI synthesis)
        if (concreteType is not null && CanConstructDesignTime(concreteType))
        {
            scenarios.Insert(0, new DiscoveredScenario(
                new PreviewScenarioInfo(
                    Id: "default",
                    Name: $"Default ({displayName})",
                    Kind: "default"),
                concreteType,
                FactoryMethod: null,
                PropertyOverrides: null,
                ApplyDesignTimeSampleContent: !hasExplicitPreviewAttrs));

            // 4. Auto-discover interactive component variant scenarios (e.g., Primary / Danger / Disabled / Loading)
            if (!hasExplicitPreviewAttrs)
            {
                AppendAutoVariantScenarios(scenarios, concreteType);
            }
        }

        return scenarios;
    }

    private static void AppendAutoVariantScenarios(List<DiscoveredScenario> scenarios, Type componentType)
    {
        var props = componentType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        string[] variantPropNames = ["Type", "Variant", "Color", "Status", "Severity"];

        PropertyInfo? primaryEnumProp = null;
        for (var n = 0; n < variantPropNames.Length && primaryEnumProp is null; n++)
        {
            for (var i = 0; i < props.Length; i++)
            {
                var p = props[i];
                if (p.CanWrite &&
                    p.PropertyType.IsEnum &&
                    string.Equals(p.Name, variantPropNames[n], StringComparison.Ordinal))
                {
                    primaryEnumProp = p;
                    break;
                }
            }
        }

        var added = 0;
        if (primaryEnumProp is not null)
        {
            var enumValues = Enum.GetValues(primaryEnumProp.PropertyType);
            for (var i = 0; i < enumValues.Length && added < 6; i++)
            {
                var val = enumValues.GetValue(i);
                if (val is null) continue;
                var valName = val.ToString() ?? string.Empty;
                if (i == 0 && string.Equals(valName, "Default", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                scenarios.Add(new DiscoveredScenario(
                    new PreviewScenarioInfo(
                        Id: $"auto:{primaryEnumProp.Name}={valName}",
                        Name: $"{primaryEnumProp.Name}: {valName}",
                        Kind: "autoVariant"),
                    componentType,
                    FactoryMethod: null,
                    PropertyOverrides: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        [primaryEnumProp.Name] = val
                    },
                    ApplyDesignTimeSampleContent: true));
                added++;
            }
        }

        string[] stateBoolNames = ["Danger", "Disabled", "Loading"];
        for (var s = 0; s < stateBoolNames.Length && added < 8; s++)
        {
            var stateProp = props.FirstOrDefault(p =>
                p.CanWrite &&
                p.PropertyType == typeof(bool) &&
                string.Equals(p.Name, stateBoolNames[s], StringComparison.Ordinal));
            if (stateProp is null) continue;

            var overrides = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [stateProp.Name] = true
            };
            if (string.Equals(stateProp.Name, "Danger", StringComparison.Ordinal) && primaryEnumProp is not null)
            {
                try
                {
                    var primaryVal = Enum.Parse(primaryEnumProp.PropertyType, "Primary", ignoreCase: true);
                    overrides[primaryEnumProp.Name] = primaryVal;
                }
                catch
                {
                    // Keep default variant.
                }
            }

            scenarios.Add(new DiscoveredScenario(
                new PreviewScenarioInfo(
                    Id: $"auto:{stateProp.Name}=true",
                    Name: $"State: {stateProp.Name}",
                    Kind: "autoVariant"),
                componentType,
                FactoryMethod: null,
                PropertyOverrides: overrides,
                ApplyDesignTimeSampleContent: true));
            added++;
        }
    }

    public static WowComponent? InstantiateScenario(
        DiscoveredScenario scenario,
        out string? error,
        DesignTimeAmbientServices? ambient = null)
    {
        error = null;
        try
        {
            if (scenario.FactoryMethod is not null)
            {
                var args = BuildDefaultArguments(scenario.FactoryMethod.GetParameters());
                var created = scenario.FactoryMethod.Invoke(null, args) as WowComponent;
                if (created is not null && ambient is not null)
                {
                    InjectRuntimeAmbientProperties(created, ambient);
                }
                return created;
            }

            if (scenario.ComponentType is null)
            {
                error = "No component type matched.";
                return null;
            }

            var targetType = CloseGenericComponentType(scenario.ComponentType);
            if (targetType is null)
            {
                error = $"Generic component '{scenario.ComponentType.Name}' could not be closed automatically. Add a static [WowPreview] factory method.";
                return null;
            }

            var instance = TryConstructDesignTimeComponent(targetType, out error, ambient?.Bundle);
            if (instance is null)
            {
                return null;
            }

            HydrateDesignTimeProperties(instance, scenario.ApplyDesignTimeSampleContent, scenario.PropertyOverrides, ambient);
            return instance;
        }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            error = $"{tie.InnerException.GetType().Name}: {tie.InnerException.Message}";
            return null;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    public static WowComponent? TryConstructDesignTimeComponent(
        Type rawType,
        out string? error,
        LoadedPreviewBundle? bundle = null)
    {
        error = null;
        var targetType = CloseGenericComponentType(rawType);
        if (targetType is null)
        {
            error = $"Generic component '{rawType.Name}' could not be closed.";
            return null;
        }

        // 1. Prefer zero-arg or all-optional constructor
        var defaultCtor = FindBestDefaultConstructor(targetType);
        if (defaultCtor is not null)
        {
            try
            {
                var ctorArgs = BuildDefaultArguments(defaultCtor.GetParameters());
                if (defaultCtor.Invoke(ctorArgs) is WowComponent directCreated)
                {
                    return directCreated;
                }
            }
            catch
            {
                // Fall through to parameterized synthesis if optional-null default constructor threw.
            }
        }

        // 2. Fallback: design-time DI / parameterized constructor synthesis
        var ctors = targetType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .OrderBy(static c => c.GetParameters().Length)
            .ToArray();
        Exception? lastError = null;
        for (var i = 0; i < ctors.Length; i++)
        {
            var ctor = ctors[i];
            var ps = ctor.GetParameters();
            var args = new object?[ps.Length];
            var ok = true;
            for (var p = 0; p < ps.Length; p++)
            {
                var param = ps[p];
                if (param.HasDefaultValue && (param.DefaultValue is not null || !ShouldSynthesizeNonNullForOptionalParameter(param)))
                {
                    args[p] = param.DefaultValue;
                }
                else if (TrySynthesizeValue(param.ParameterType, param.Name, depth: 0, new HashSet<Type>(), bundle, out var val))
                {
                    args[p] = val;
                }
                else
                {
                    ok = false;
                    break;
                }
            }

            if (!ok) continue;

            try
            {
                if (ctor.Invoke(args) is WowComponent created)
                {
                    return created;
                }
            }
            catch (TargetInvocationException tie)
            {
                lastError = tie.InnerException ?? tie;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        error = lastError is not null
            ? $"Component '{StripGenericArity(targetType.Name)}' design-time construction failed: {lastError.Message}"
            : $"Component '{StripGenericArity(targetType.Name)}' requires constructor parameters. Add a static [WowPreview] factory method.";
        return null;
    }

    private static bool ShouldSynthesizeNonNullForOptionalParameter(ParameterInfo param)
    {
        return param.ParameterType == typeof(TimeProvider)
            || param.ParameterType == typeof(IServiceProvider);
    }

    private static void InjectRuntimeAmbientProperties(WowComponent instance, DesignTimeAmbientServices ambient)
    {
        var props = instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance);
        for (var i = 0; i < props.Length; i++)
        {
            var p = props[i];
            if (!p.CanWrite || p.GetIndexParameters().Length != 0) continue;

            try
            {
                if (p.PropertyType == typeof(PortalOverlayManager) && ambient.Overlays is not null && p.GetValue(instance) is null)
                {
                    p.SetValue(instance, ambient.Overlays);
                }
                else if (p.PropertyType == typeof(FocusManager) && ambient.Focus is not null && p.GetValue(instance) is null)
                {
                    p.SetValue(instance, ambient.Focus);
                }
                else if (p.PropertyType == typeof(RenderFramePipeline) && ambient.Pipeline is not null && p.GetValue(instance) is null)
                {
                    p.SetValue(instance, ambient.Pipeline);
                }
            }
            catch
            {
                // Ignore read-guard exceptions on specialized properties.
            }
        }
    }

    public static void HydrateDesignTimeProperties(
        WowComponent instance,
        bool applySampleContent,
        IReadOnlyDictionary<string, object?>? propertyOverrides = null,
        DesignTimeAmbientServices? ambient = null)
    {
        var type = instance.GetType();
        var props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var simpleName = StripGenericArity(type.Name);
        var bundle = ambient?.Bundle;
        var isTopLevel = ambient?.IsTopLevelTarget ?? false;

        if (ambient is not null)
        {
            InjectRuntimeAmbientProperties(instance, ambient);
        }

        // 1. Hydrate null reactive signals, required delegates (e.g. KeySelector), and required / parent host objects
        for (var i = 0; i < props.Length; i++)
        {
            var p = props[i];
            if (!p.CanWrite || !p.CanRead || p.GetIndexParameters().Length != 0) continue;

            object? current;
            try { current = p.GetValue(instance); } catch { continue; }
            if (current is not null) continue;

            var pt = p.PropertyType;
            var isRequiredMember = p.IsDefined(typeof(RequiredMemberAttribute), inherit: true);

            if (TryCreateDefaultSignal(pt, bundle, out var sig))
            {
                try { p.SetValue(instance, sig); } catch { }
            }
            else if (pt == typeof(Func<Task>))
            {
                try { p.SetValue(instance, (Func<Task>)(static () => Task.CompletedTask)); } catch { }
            }
            else if (typeof(Delegate).IsAssignableFrom(pt) &&
                     (isRequiredMember ||
                      string.Equals(p.Name, "KeySelector", StringComparison.Ordinal) ||
                      string.Equals(p.Name, "TextSelector", StringComparison.Ordinal)))
            {
                if (PreviewDelegateFactory.TryCreate(
                        pt,
                        p.Name,
                        t => TrySynthesizeValue(t, p.Name, 1, new HashSet<Type>(), bundle, out var v) ? v : null,
                        out var del) &&
                    del is not null)
                {
                    try { p.SetValue(instance, del); } catch { }
                }
            }
            else if (isTopLevel &&
                     !pt.IsValueType &&
                     pt != typeof(string) &&
                     pt != type &&
                     !typeof(Delegate).IsAssignableFrom(pt) &&
                     !typeof(IEnumerable).IsAssignableFrom(pt) &&
                     (isRequiredMember || IsLikelyParentHostOrViewModelProperty(p)))
            {
                var visiting = new HashSet<Type> { type };
                if (TrySynthesizeValue(pt, p.Name, depth: 0, visiting, bundle, out var hostObj) && hostObj is not null)
                {
                    try { p.SetValue(instance, hostObj); } catch { }
                }
            }
        }

        if (applySampleContent)
        {
            // 2. Top-level icon enum hydration (e.g. AntIcon / ArcIcon where default(Enum) == 0 == None)
            if (simpleName.Contains("Icon", StringComparison.OrdinalIgnoreCase))
            {
                HydrateDefaultIconEnum(instance, props);
            }

            // 3. Top-level Overlay / Modal / Dialog / Drawer / Sheet / Popover / Tooltip / Popconfirm / Tour / Toast auto-open
            if (isTopLevel && IsOverlayComponent(simpleName, props))
            {
                HydrateTopLevelOverlay(instance, simpleName, props);
            }

            // 4. Smart data-driven collection hydration (Options, Items, Tabs, Columns, DataSource, Points, TreeData, etc.)
            HydrateEmptyCollectionProperties(instance, simpleName, props, propertyOverrides, bundle);

            // 5. Readable sample text/markdown/code for standalone controls whose default text is blank
            if (instance.DefaultSlot is null)
            {
                HydrateStandaloneTextProperties(instance, simpleName, props, isTopLevel);
            }
        }

        // 6. Apply explicit scenario / attribute property overrides last (always wins over sample defaults)
        if (propertyOverrides is not null)
        {
            foreach (var kv in propertyOverrides)
            {
                var prop = props.FirstOrDefault(p =>
                    p.CanWrite &&
                    p.GetIndexParameters().Length == 0 &&
                    string.Equals(p.Name, kv.Key, StringComparison.OrdinalIgnoreCase));
                if (prop is null) continue;

                try
                {
                    if (TryConvertPropertyValue(kv.Value, prop.PropertyType, out var converted))
                    {
                        prop.SetValue(instance, converted);
                    }
                }
                catch
                {
                    // Ignore incompatible override values.
                }
            }
        }
    }

    private static bool IsLikelyParentHostOrViewModelProperty(PropertyInfo prop)
    {
        var name = prop.Name;
        if (string.Equals(name, "App", StringComparison.Ordinal) ||
            string.Equals(name, "Host", StringComparison.Ordinal) ||
            string.Equals(name, "ViewModel", StringComparison.Ordinal) ||
            string.Equals(name, "Controller", StringComparison.Ordinal) ||
            string.Equals(name, "Workbench", StringComparison.Ordinal))
        {
            return prop.PropertyType.IsClass && !prop.PropertyType.IsAbstract;
        }
        return false;
    }

    private static void HydrateDefaultIconEnum(WowComponent instance, PropertyInfo[] props)
    {
        string[] iconPropNames = ["Name", "Icon", "Kind", "Glyph"];
        for (var k = 0; k < iconPropNames.Length; k++)
        {
            var p = props.FirstOrDefault(pr =>
                pr.CanWrite && pr.CanRead &&
                pr.PropertyType.IsEnum &&
                string.Equals(pr.Name, iconPropNames[k], StringComparison.Ordinal));
            if (p is null) continue;

            try
            {
                var cur = p.GetValue(instance);
                if (cur is not null && Convert.ToInt64(cur, CultureInfo.InvariantCulture) == 0L)
                {
                    var vals = Enum.GetValues(p.PropertyType);
                    for (var v = 0; v < vals.Length; v++)
                    {
                        var candidate = vals.GetValue(v);
                        if (candidate is not null && Convert.ToInt64(candidate, CultureInfo.InvariantCulture) != 0L)
                        {
                            p.SetValue(instance, candidate);
                            return;
                        }
                    }
                }
            }
            catch
            {
                // Ignore enum conversion issues.
            }
        }
    }

    private static bool IsOverlayComponent(string simpleName, PropertyInfo[] props)
    {
        var hasOpenFlag = props.Any(static p =>
            p.CanWrite &&
            p.PropertyType == typeof(bool) &&
            (string.Equals(p.Name, "Open", StringComparison.Ordinal) ||
             string.Equals(p.Name, "IsOpen", StringComparison.Ordinal) ||
             string.Equals(p.Name, "Visible", StringComparison.Ordinal)));
        if (!hasOpenFlag)
        {
            return false;
        }

        if (props.Any(static p => p.PropertyType == typeof(PortalOverlayManager)))
        {
            return true;
        }

        string[] overlayKeywords =
        [
            "Modal", "Dialog", "Drawer", "Sheet", "Popover", "Popconfirm",
            "Tooltip", "HoverCard", "Tour", "Toast", "Popup", "Dropdown", "CommandPalette"
        ];
        for (var i = 0; i < overlayKeywords.Length; i++)
        {
            if (simpleName.Contains(overlayKeywords[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static void HydrateTopLevelOverlay(WowComponent instance, string simpleName, PropertyInfo[] props)
    {
        string[] openNames = ["Open", "IsOpen", "Visible"];
        for (var i = 0; i < openNames.Length; i++)
        {
            var openProp = props.FirstOrDefault(p =>
                p.CanWrite && p.PropertyType == typeof(bool) &&
                string.Equals(p.Name, openNames[i], StringComparison.Ordinal));
            if (openProp is not null)
            {
                try { openProp.SetValue(instance, true); } catch { }
                break;
            }
        }

        TrySetStringIfBlank(instance, props, ["Title", "Header"], $"{simpleName} Preview");
        TrySetStringIfBlank(
            instance,
            props,
            ["Description", "BodyText", "Content", "Message", "SubTitle", "Subtitle", "Text"],
            "Interactive design-time preview content.");

        var isAnchoredTriggerOverlay =
            simpleName.Contains("Tooltip", StringComparison.OrdinalIgnoreCase) ||
            simpleName.Contains("Popover", StringComparison.OrdinalIgnoreCase) ||
            simpleName.Contains("Popconfirm", StringComparison.OrdinalIgnoreCase) ||
            simpleName.Contains("HoverCard", StringComparison.OrdinalIgnoreCase) ||
            simpleName.Contains("Dropdown", StringComparison.OrdinalIgnoreCase);

        if (instance.DefaultSlot is null)
        {
            if (isAnchoredTriggerOverlay)
            {
                instance.DefaultSlot = CreateDesignTimeTriggerPillSlot($"{simpleName} Trigger");
            }
            else
            {
                instance.DefaultSlot = CreateDesignTimeBodyTextSlot("Design-time portal body content.");
            }
        }
    }

    public static WowSlot CreateDesignTimeTriggerPillSlot(string label)
    {
        return (ref ComponentMountContext ctx, NodeId parent, NodeId _, ref DisposableBag _) =>
        {
            var pill = ctx.Arena.CreateNode(ElementTag.Button, "<design-time-trigger>");
            ctx.Arena.AppendChild(parent, pill);
            StyleResolver.SetInlineStyle(ctx.Arena, pill, new StyleDeclaration
            {
                IsFlexRow = true,
                AlignItems = 2,
                JustifyContent = 1,
                Height = 32f,
                Padding = EdgeInsets.Symmetric(0f, 14f),
                Background = new ColorRgba(22, 119, 255, 24),
                Border = EdgeInsets.All(1f),
                BorderColor = new ColorRgba(22, 119, 255, 140),
                BorderRadius = 6f,
                Color = new ColorRgba(22, 119, 255, 255),
                FontSize = 13f
            });
            var txt = ctx.Arena.CreateNode(ElementTag.Text, "<design-time-trigger-text>");
            ctx.Arena.AppendChild(pill, txt);
            ctx.Arena.SetText(txt, label);
        };
    }

    public static WowSlot CreateDesignTimeBodyTextSlot(string text)
    {
        return (ref ComponentMountContext ctx, NodeId parent, NodeId _, ref DisposableBag _) =>
        {
            var box = ctx.Arena.CreateNode(ElementTag.Div, "<design-time-slot>");
            ctx.Arena.AppendChild(parent, box);
            StyleResolver.SetInlineStyle(ctx.Arena, box, new StyleDeclaration
            {
                IsFlexRow = true,
                AlignItems = 2,
                Gap = 8f,
                Padding = EdgeInsets.Symmetric(8f, 12f),
                Border = EdgeInsets.All(1f),
                BorderColor = new ColorRgba(128, 128, 128, 72),
                BorderRadius = 6f,
                Background = new ColorRgba(22, 119, 255, 16)
            });
            var lbl = ctx.Arena.CreateNode(ElementTag.Text, "<design-time-slot-text>");
            ctx.Arena.AppendChild(box, lbl);
            ctx.Arena.SetText(lbl, text);
            StyleResolver.SetInlineStyle(ctx.Arena, lbl, new StyleDeclaration
            {
                FontSize = 13f,
                Color = new ColorRgba(100, 116, 139, 245)
            });
        };
    }

    private static void HydrateEmptyCollectionProperties(
        WowComponent instance,
        string componentSimpleName,
        PropertyInfo[] props,
        IReadOnlyDictionary<string, object?>? explicitOverrides,
        LoadedPreviewBundle? bundle)
    {
        string? firstSeededKey = null;
        for (var i = 0; i < props.Length; i++)
        {
            var p = props[i];
            if (!p.CanWrite || !p.CanRead || p.GetIndexParameters().Length != 0) continue;
            if (!SeedableCollectionPropertyNames.Contains(p.Name)) continue;
            if (explicitOverrides is not null && explicitOverrides.Keys.Any(k => string.Equals(k, p.Name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (!TryGetCollectionElementType(p.PropertyType, out var elemType) || elemType is null)
            {
                continue;
            }

            try
            {
                var current = p.GetValue(instance);
                if (IsNonEmptyEnumerable(current))
                {
                    continue;
                }

                if (TryBuildSampleCollection(p.PropertyType, elemType, p.Name, componentSimpleName, bundle, out var collection, out var sampleFirstKey) &&
                    collection is not null)
                {
                    p.SetValue(instance, collection);
                    firstSeededKey ??= sampleFirstKey;
                }
            }
            catch
            {
                // Ignore setter validation failures on specialized collection properties.
            }
        }

        if (!string.IsNullOrEmpty(firstSeededKey))
        {
            TrySetStringIfBlank(instance, props, ["ActiveKey", "SelectedKey", "SelectedValue", "DefaultActiveKey", "DefaultValue"], firstSeededKey!);
        }
    }

    private static bool IsNonEmptyEnumerable(object? current)
    {
        if (current is null) return false;
        if (current is ICollection col) return col.Count > 0;
        if (current is IEnumerable enumerable)
        {
            var enumerator = enumerable.GetEnumerator();
            try
            {
                return enumerator.MoveNext();
            }
            finally
            {
                (enumerator as IDisposable)?.Dispose();
            }
        }
        return false;
    }

    private static bool TryGetCollectionElementType(Type propType, out Type? elementType)
    {
        elementType = null;
        if (propType == typeof(string)) return false;

        if (propType.IsArray)
        {
            elementType = propType.GetElementType();
            return elementType is not null;
        }

        if (propType.IsGenericType)
        {
            var def = propType.GetGenericTypeDefinition();
            if (def == typeof(IReadOnlyList<>) ||
                def == typeof(IList<>) ||
                def == typeof(List<>) ||
                def == typeof(IEnumerable<>) ||
                def == typeof(ICollection<>) ||
                def == typeof(IReadOnlyCollection<>))
            {
                elementType = propType.GetGenericArguments()[0];
                return true;
            }
        }

        return false;
    }

    private static bool TryBuildSampleCollection(
        Type targetCollectionType,
        Type elemType,
        string propName,
        string componentName,
        LoadedPreviewBundle? bundle,
        out object? collection,
        out string? firstKey)
    {
        collection = null;
        firstKey = null;

        var count = (elemType == typeof(double) || elemType == typeof(float) || elemType == typeof(int)) ? 5 : 3;
        var listType = typeof(List<>).MakeGenericType(elemType);
        var list = (IList)Activator.CreateInstance(listType)!;

        for (var idx = 1; idx <= count; idx++)
        {
            if (!TrySynthesizeSampleItem(elemType, idx, propName, componentName, bundle, out var item, out var itemKey) || item is null)
            {
                break;
            }
            list.Add(item);
            if (idx == 1)
            {
                firstKey = itemKey;
            }
        }

        if (list.Count == 0)
        {
            return false;
        }

        if (targetCollectionType.IsArray)
        {
            var arr = Array.CreateInstance(elemType, list.Count);
            list.CopyTo(arr, 0);
            collection = arr;
            return true;
        }

        if (targetCollectionType.IsAssignableFrom(listType))
        {
            collection = list;
            return true;
        }

        return false;
    }

    private static bool TrySynthesizeSampleItem(
        Type elemType,
        int index,
        string collectionPropName,
        string componentName,
        LoadedPreviewBundle? bundle,
        out object? item,
        out string? extractedKey)
    {
        item = null;
        extractedKey = null;

        string[] sampleLabels = ["Overview", "Analytics", "Settings", "Activity", "Reports"];
        double[] sampleNumbers = [38.0, 74.0, 56.0, 88.0, 62.0];
        var label = sampleLabels[(index - 1) % sampleLabels.Length];
        var num = sampleNumbers[(index - 1) % sampleNumbers.Length];
        var key = $"item-{index}";

        if (elemType == typeof(string))
        {
            item = label;
            extractedKey = label;
            return true;
        }
        if (elemType == typeof(double))
        {
            item = num;
            return true;
        }
        if (elemType == typeof(float))
        {
            item = (float)num;
            return true;
        }
        if (elemType == typeof(int))
        {
            item = (int)num;
            return true;
        }
        if (elemType.IsEnum)
        {
            var vals = Enum.GetValues(elemType);
            if (vals.Length == 0) return false;
            item = vals.GetValue((index - 1) % vals.Length);
            extractedKey = item?.ToString();
            return item is not null;
        }

        if (elemType.IsInterface || elemType.IsAbstract || elemType.ContainsGenericParameters)
        {
            return false;
        }

        var elemName = StripGenericArity(elemType.Name);
        var nounPrefix = elemName.Contains("Column", StringComparison.OrdinalIgnoreCase) ? "Column"
            : elemName.Contains("Tab", StringComparison.OrdinalIgnoreCase) ? "Tab"
            : elemName.Contains("Step", StringComparison.OrdinalIgnoreCase) ? "Step"
            : elemName.Contains("Node", StringComparison.OrdinalIgnoreCase) || elemName.Contains("Tree", StringComparison.OrdinalIgnoreCase) ? "Node"
            : elemName.Contains("Point", StringComparison.OrdinalIgnoreCase) || componentName.Contains("Chart", StringComparison.OrdinalIgnoreCase) ? "Q"
            : "Option";

        var displayLabel = nounPrefix == "Q" ? $"Q{index}" : $"{nounPrefix} {index} ({label})";
        if (elemName.Contains("Column", StringComparison.OrdinalIgnoreCase) ||
            elemName.Contains("Tab", StringComparison.OrdinalIgnoreCase) ||
            elemName.Contains("Option", StringComparison.OrdinalIgnoreCase) ||
            elemName.Contains("Breadcrumb", StringComparison.OrdinalIgnoreCase))
        {
            displayLabel = nounPrefix == "Option" ? label : $"{nounPrefix} {index}";
        }

        // Prefer parameterized record/data constructor when available, else default constructor + property hydration
        var ctors = elemType.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .OrderByDescending(static c => c.GetParameters().Length)
            .ToArray();

        object? created = null;
        if (ctors.Length == 0 && elemType.IsValueType)
        {
            created = Activator.CreateInstance(elemType);
        }
        else
        {
            for (var c = 0; c < ctors.Length && created is null; c++)
            {
                var ps = ctors[c].GetParameters();
                var args = new object?[ps.Length];
                var ok = true;
                for (var p = 0; p < ps.Length; p++)
                {
                    if (!TryResolveSampleMemberValue(ps[p].ParameterType, ps[p].Name ?? string.Empty, ps[p].HasDefaultValue, ps[p].DefaultValue, index, key, displayLabel, num, elemName, bundle, out args[p]))
                    {
                        ok = false;
                        break;
                    }
                }
                if (!ok) continue;
                try
                {
                    created = ctors[c].Invoke(args);
                }
                catch
                {
                    // Try simpler constructor.
                }
            }
        }

        if (created is null)
        {
            return false;
        }

        // Populate writable/init properties on records/POCOs (e.g. AntTableColumn<TRow> { Key, Title, TextSelector })
        var props = elemType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        for (var i = 0; i < props.Length; i++)
        {
            var pr = props[i];
            if (!pr.CanWrite || pr.GetIndexParameters().Length != 0) continue;

            var isRequired = pr.IsDefined(typeof(RequiredMemberAttribute), inherit: true);
            object? curVal = null;
            if (pr.CanRead)
            {
                try { curVal = pr.GetValue(created); } catch { }
            }

            var needsSeed = isRequired
                || (pr.PropertyType == typeof(string) && string.IsNullOrEmpty(curVal as string) && IsPrimaryItemStringMember(pr.Name))
                || (IsNumericType(pr.PropertyType) && IsPrimaryItemMetricMember(pr.Name, elemName) && Convert.ToDouble(curVal ?? 0, CultureInfo.InvariantCulture) == 0.0)
                || (typeof(Delegate).IsAssignableFrom(pr.PropertyType) && curVal is null && pr.Name.Contains("Selector", StringComparison.OrdinalIgnoreCase));

            if (!needsSeed) continue;

            if (TryResolveSampleMemberValue(pr.PropertyType, pr.Name, hasDefault: false, defaultValue: null, index, key, displayLabel, num, elemName, bundle, out var propVal))
            {
                try { pr.SetValue(created, propVal); } catch { }
            }
        }

        // Read back the actual key/value assigned so ActiveKey/SelectedValue matches
        var keyProp = props.FirstOrDefault(static p =>
            p.CanRead && p.PropertyType == typeof(string) &&
            (string.Equals(p.Name, "Key", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(p.Name, "Value", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(p.Name, "Id", StringComparison.OrdinalIgnoreCase)));
        if (keyProp is not null)
        {
            try { extractedKey = keyProp.GetValue(created) as string; } catch { }
        }
        extractedKey ??= key;
        item = created;
        return true;
    }

    private static bool IsPrimaryItemStringMember(string name)
        => string.Equals(name, "Key", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "Id", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "Value", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "Label", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "Title", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "Text", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "Header", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "Name", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "Content", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "Description", StringComparison.OrdinalIgnoreCase);

    private static bool IsPrimaryItemMetricMember(string name, string elemTypeName)
    {
        if (elemTypeName.Contains("Column", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(name, "Width", StringComparison.OrdinalIgnoreCase))
        {
            return false; // Leave 0f so table columns flex-grow evenly
        }

        return string.Equals(name, "Value", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Y", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Amount", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Count", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Percent", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNumericType(Type t)
        => t == typeof(double) || t == typeof(float) || t == typeof(int) || t == typeof(long) || t == typeof(decimal);

    private static bool TryResolveSampleMemberValue(
        Type memberType,
        string memberName,
        bool hasDefault,
        object? defaultValue,
        int index,
        string key,
        string displayLabel,
        double numericMetric,
        string elemTypeName,
        LoadedPreviewBundle? bundle,
        out object? value)
    {
        if (memberType == typeof(string))
        {
            if (string.Equals(memberName, "Key", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(memberName, "Id", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(memberName, "Value", StringComparison.OrdinalIgnoreCase))
            {
                value = key;
                return true;
            }
            if (string.Equals(memberName, "Label", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(memberName, "Title", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(memberName, "Header", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(memberName, "Text", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(memberName, "Name", StringComparison.OrdinalIgnoreCase))
            {
                value = displayLabel;
                return true;
            }
            if (string.Equals(memberName, "Description", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(memberName, "Subtitle", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(memberName, "SubTitle", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(memberName, "Summary", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(memberName, "Content", StringComparison.OrdinalIgnoreCase))
            {
                value = $"Sample item #{index}";
                return true;
            }
            if (hasDefault)
            {
                value = defaultValue;
                return true;
            }
            value = displayLabel;
            return true;
        }

        if (memberType == typeof(bool))
        {
            if (memberName.Contains("Disable", StringComparison.OrdinalIgnoreCase) ||
                memberName.Contains("Load", StringComparison.OrdinalIgnoreCase) ||
                memberName.Contains("Danger", StringComparison.OrdinalIgnoreCase))
            {
                value = false;
                return true;
            }
            if (memberName.Contains("Select", StringComparison.OrdinalIgnoreCase) ||
                memberName.Contains("Active", StringComparison.OrdinalIgnoreCase) ||
                memberName.Contains("Expand", StringComparison.OrdinalIgnoreCase))
            {
                value = index == 1;
                return true;
            }
            value = hasDefault && defaultValue is bool db && db;
            return true;
        }

        if (IsNumericType(memberType))
        {
            var rawNum = IsPrimaryItemMetricMember(memberName, elemTypeName)
                ? numericMetric
                : (string.Equals(memberName, "Index", StringComparison.OrdinalIgnoreCase) ? index - 1 : 0.0);
            if (hasDefault && defaultValue is not null && !IsPrimaryItemMetricMember(memberName, elemTypeName))
            {
                value = defaultValue;
                return true;
            }
            value = Convert.ChangeType(rawNum, memberType, CultureInfo.InvariantCulture);
            return true;
        }

        if (typeof(Delegate).IsAssignableFrom(memberType))
        {
            if (memberName.Contains("Filter", StringComparison.OrdinalIgnoreCase) && Nullable.GetUnderlyingType(memberType) is null && hasDefault)
            {
                value = defaultValue;
                return true;
            }
            if (PreviewDelegateFactory.TryCreate(
                    memberType,
                    memberName,
                    t => TrySynthesizeValue(t, memberName, 1, new HashSet<Type>(), bundle, out var v) ? v : null,
                    out var del))
            {
                value = del;
                return true;
            }
        }

        if (hasDefault)
        {
            value = defaultValue;
            return true;
        }

        return TrySynthesizeValue(memberType, memberName, depth: 1, new HashSet<Type>(), bundle, out value);
    }

    private static void HydrateStandaloneTextProperties(
        WowComponent instance,
        string simpleName,
        PropertyInfo[] props,
        bool isTopLevel)
    {
        // Markdown & Code viewer components
        if (TrySetStringIfBlank(
                instance,
                props,
                ["Markdown"],
                "### Live Markdown Preview\n- **Zero-reflection** incremental AST\n- Inline `code` and GFM support"))
        {
            return;
        }

        if (TrySetStringIfBlank(
                instance,
                props,
                ["Code"],
                "var count = new Signal<int>(42);\nConsole.WriteLine(count.Value);"))
        {
            return;
        }

        if (simpleName.Contains("Address", StringComparison.OrdinalIgnoreCase) &&
            TrySetStringIfBlank(instance, props, ["Address", "Value"], "0x71C7656EC7ab88b098defB751B7401B5f6d8976F"))
        {
            return;
        }

        var isButtonLike = simpleName.Contains("Button", StringComparison.OrdinalIgnoreCase);
        var isTagLike = simpleName.Contains("Tag", StringComparison.OrdinalIgnoreCase) ||
                        simpleName.Contains("Badge", StringComparison.OrdinalIgnoreCase);
        var isInputLike = simpleName.Contains("Input", StringComparison.OrdinalIgnoreCase) ||
                          simpleName.Contains("Field", StringComparison.OrdinalIgnoreCase) ||
                          simpleName.Contains("Textarea", StringComparison.OrdinalIgnoreCase) ||
                          simpleName.Contains("Search", StringComparison.OrdinalIgnoreCase) ||
                          simpleName.Contains("Select", StringComparison.OrdinalIgnoreCase) ||
                          simpleName.Contains("Picker", StringComparison.OrdinalIgnoreCase) ||
                          simpleName.Contains("Mentions", StringComparison.OrdinalIgnoreCase) ||
                          simpleName.Contains("AutoComplete", StringComparison.OrdinalIgnoreCase);
        var isCardLike = simpleName.Contains("Card", StringComparison.OrdinalIgnoreCase);
        var isAlertLike = simpleName.Contains("Alert", StringComparison.OrdinalIgnoreCase) ||
                          simpleName.Contains("Result", StringComparison.OrdinalIgnoreCase) ||
                          simpleName.Contains("Banner", StringComparison.OrdinalIgnoreCase);

        if (isInputLike)
        {
            TrySetStringIfBlank(instance, props, ["Placeholder", "Label", "Text"], "Enter text...");
            return;
        }

        var isKnownTextControl = isButtonLike || isTagLike || isCardLike || isAlertLike ||
                                 simpleName.Contains("Link", StringComparison.OrdinalIgnoreCase) ||
                                 simpleName.Contains("Title", StringComparison.OrdinalIgnoreCase) ||
                                 simpleName.Contains("Text", StringComparison.OrdinalIgnoreCase) ||
                                 simpleName.Contains("Paragraph", StringComparison.OrdinalIgnoreCase) ||
                                 simpleName.Contains("Divider", StringComparison.OrdinalIgnoreCase) ||
                                 simpleName.Contains("Checkbox", StringComparison.OrdinalIgnoreCase) ||
                                 simpleName.Contains("Radio", StringComparison.OrdinalIgnoreCase) ||
                                 simpleName.Contains("Switch", StringComparison.OrdinalIgnoreCase) ||
                                 simpleName.Contains("FormItem", StringComparison.OrdinalIgnoreCase) ||
                                 simpleName.Contains("Avatar", StringComparison.OrdinalIgnoreCase) ||
                                 simpleName.Contains("Empty", StringComparison.OrdinalIgnoreCase) ||
                                 simpleName.Contains("Bubble", StringComparison.OrdinalIgnoreCase);

        if (!isKnownTextControl && !isTopLevel)
        {
            return;
        }

        var sampleText = isButtonLike ? "Button"
            : isTagLike ? "Tag"
            : isAlertLike ? "Informational Alert"
            : simpleName.Contains("Paragraph", StringComparison.OrdinalIgnoreCase) ? "Sample paragraph typography rendered in WowUI Live Preview."
            : simpleName.Contains("Avatar", StringComparison.OrdinalIgnoreCase) ? "WU"
            : simpleName;

        string[] textProps = isCardLike
            ? ["Title", "Header", "Text", "Description"]
            : isAlertLike
                ? ["Message", "Title", "SubTitle", "Description", "Text"]
                : ["Text", "Label", "Title", "Content", "Description", "Header"];

        TrySetStringIfBlank(instance, props, textProps, sampleText);
    }

    private static bool TrySetStringIfBlank(WowComponent instance, PropertyInfo[] props, string[] candidateNames, string fallbackText)
    {
        for (var k = 0; k < candidateNames.Length; k++)
        {
            var prop = props.FirstOrDefault(p =>
                p.CanWrite && p.CanRead &&
                p.PropertyType == typeof(string) &&
                string.Equals(p.Name, candidateNames[k], StringComparison.Ordinal));
            if (prop is null) continue;

            try
            {
                var existing = prop.GetValue(instance) as string;
                if (string.IsNullOrWhiteSpace(existing))
                {
                    prop.SetValue(instance, fallbackText);
                }
                return true;
            }
            catch
            {
                // Ignore setter failures.
            }
        }
        return false;
    }

    public static bool TryConvertPropertyValue(object? rawValue, Type targetType, out object? converted)
    {
        var underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;

        if (rawValue is null)
        {
            converted = targetType.IsValueType && Nullable.GetUnderlyingType(targetType) is null
                ? Activator.CreateInstance(targetType)
                : null;
            return true;
        }

        if (underlying.IsInstanceOfType(rawValue))
        {
            converted = rawValue;
            return true;
        }

        if (rawValue is PreviewExpressionEvaluator.EnumToken enumTok)
        {
            if (underlying.IsEnum)
            {
                try
                {
                    converted = Enum.Parse(underlying, enumTok.MemberName, ignoreCase: true);
                    return true;
                }
                catch
                {
                    converted = null;
                    return false;
                }
            }
            if (underlying == typeof(string))
            {
                converted = enumTok.MemberName;
                return true;
            }
        }

        var str = rawValue as string ?? PreviewExpressionEvaluator.FormatValue(rawValue);

        if (underlying == typeof(string))
        {
            converted = str;
            return true;
        }

        if (underlying == typeof(bool))
        {
            if (rawValue is bool b) { converted = b; return true; }
            if (bool.TryParse(str, out var pb)) { converted = pb; return true; }
            converted = null;
            return false;
        }

        if (underlying.IsEnum)
        {
            var member = str.Contains('.', StringComparison.Ordinal) ? str[(str.LastIndexOf('.') + 1)..] : str;
            try
            {
                converted = Enum.Parse(underlying, member, ignoreCase: true);
                return true;
            }
            catch
            {
                converted = null;
                return false;
            }
        }

        if (underlying == typeof(int) && double.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out var di))
        {
            converted = (int)Math.Round(di);
            return true;
        }
        if (underlying == typeof(float) && float.TryParse(str.TrimEnd('p', 'x', 'f', 'F'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f))
        {
            converted = f;
            return true;
        }
        if (underlying == typeof(double) && double.TryParse(str.TrimEnd('p', 'x', 'd', 'D'), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
        {
            converted = d;
            return true;
        }
        if (underlying == typeof(ColorRgba) && ColorRgba.TryParse(str, out var col))
        {
            converted = col;
            return true;
        }

        converted = null;
        return false;
    }

    private static Type? CloseGenericComponentType(Type type)
    {
        if (!type.ContainsGenericParameters) return type;
        if (!type.IsGenericTypeDefinition) return null;

        try
        {
            var gParams = type.GetGenericArguments();
            var gArgs = new Type[gParams.Length];
            for (var i = 0; i < gParams.Length; i++)
            {
                gArgs[i] = SelectGenericTypeArgument(gParams[i]);
            }
            return type.MakeGenericType(gArgs);
        }
        catch
        {
            return null;
        }
    }

    private static Type SelectGenericTypeArgument(Type genericParam)
    {
        var constraints = genericParam.GetGenericParameterConstraints();

        // 1. Check `where TEnum : struct, Enum` BEFORE `NotNullableValueTypeConstraint`!
        for (var i = 0; i < constraints.Length; i++)
        {
            if (constraints[i] == typeof(Enum))
            {
                return typeof(PreviewSampleOption);
            }
        }

        // 2. Concrete base class constraint
        for (var i = 0; i < constraints.Length; i++)
        {
            var c = constraints[i];
            if (!c.IsInterface && !c.IsAbstract && c != typeof(ValueType) && c != typeof(object) && c != typeof(Enum))
            {
                return c;
            }
        }

        var attrs = genericParam.GenericParameterAttributes;
        if ((attrs & GenericParameterAttributes.NotNullableValueTypeConstraint) != 0)
        {
            return typeof(int);
        }

        if ((attrs & GenericParameterAttributes.DefaultConstructorConstraint) != 0)
        {
            return ConstraintsSatisfiedBy(constraints, typeof(PreviewSampleRecord))
                ? typeof(PreviewSampleRecord)
                : typeof(object);
        }

        return typeof(string);
    }

    private static bool ConstraintsSatisfiedBy(Type[] constraints, Type candidate)
    {
        for (var i = 0; i < constraints.Length; i++)
        {
            if (!constraints[i].IsAssignableFrom(candidate))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryCreateDefaultSignal(Type signalType, LoadedPreviewBundle? bundle, out object? instance)
    {
        instance = null;
        if (!signalType.IsGenericType) return false;
        var def = signalType.GetGenericTypeDefinition();
        if (def != typeof(Signal<>) && def != typeof(IReadOnlySignal<>)) return false;

        var elemType = signalType.GetGenericArguments()[0];
        TrySynthesizeValue(elemType, null, depth: 0, new HashSet<Type>(), bundle, out var innerVal);
        try
        {
            var concrete = typeof(Signal<>).MakeGenericType(elemType);
            var ctors = concrete.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
            for (var i = 0; i < ctors.Length; i++)
            {
                var ps = ctors[i].GetParameters();
                if (ps.Length >= 1 && ps[0].ParameterType.IsAssignableFrom(elemType))
                {
                    var args = new object?[ps.Length];
                    args[0] = innerVal;
                    for (var k = 1; k < ps.Length; k++)
                    {
                        args[k] = ps[k].HasDefaultValue ? ps[k].DefaultValue : null;
                    }
                    instance = ctors[i].Invoke(args);
                    if (instance is not null) return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryCreateDefaultR3ReactiveValue(Type targetType, LoadedPreviewBundle? bundle, out object? instance)
    {
        instance = null;
        if (!targetType.IsGenericType) return false;
        var def = targetType.GetGenericTypeDefinition();
        var elemType = targetType.GetGenericArguments()[0];

        if (def == typeof(R3.ReactiveProperty<>) || def == typeof(R3.ReadOnlyReactiveProperty<>))
        {
            TrySynthesizeValue(elemType, null, depth: 1, new HashSet<Type>(), bundle, out var innerVal);
            try
            {
                var concrete = typeof(R3.ReactiveProperty<>).MakeGenericType(elemType);
                instance = Activator.CreateInstance(concrete, innerVal);
                return instance is not null;
            }
            catch
            {
                return false;
            }
        }

        if (def == typeof(R3.BindableReactiveProperty<>))
        {
            TrySynthesizeValue(elemType, null, depth: 1, new HashSet<Type>(), bundle, out var innerVal);
            try
            {
                instance = Activator.CreateInstance(targetType, innerVal);
                return instance is not null;
            }
            catch
            {
                return false;
            }
        }

        if (def == typeof(R3.Observable<>))
        {
            try
            {
                var emptyMethod = typeof(R3.Observable)
                    .GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .FirstOrDefault(static m => m.Name == "Empty" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
                instance = emptyMethod?.MakeGenericMethod(elemType).Invoke(null, null);
                return instance is not null;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    private static bool TryResolveStaticSingleton(Type type, out object? value)
    {
        value = null;
        if (type == typeof(TimeProvider))
        {
            value = TimeProvider.System;
            return true;
        }
        if (type == typeof(IClipboard))
        {
            value = new InMemoryClipboard();
            return true;
        }
        if (type == typeof(IFileDialogService))
        {
            value = new InMemoryFileDialogService();
            return true;
        }
        if (type == typeof(CultureInfo))
        {
            value = CultureInfo.InvariantCulture;
            return true;
        }

        string[] singletonMemberNames = ["System", "Default", "Instance", "Shared", "Empty", "Null", "InvariantCulture"];
        for (var i = 0; i < singletonMemberNames.Length; i++)
        {
            try
            {
                var prop = type.GetProperty(singletonMemberNames[i], BindingFlags.Public | BindingFlags.Static);
                if (prop is not null && prop.CanRead && prop.GetIndexParameters().Length == 0 && type.IsAssignableFrom(prop.PropertyType))
                {
                    var v = prop.GetValue(null);
                    if (v is not null)
                    {
                        value = v;
                        return true;
                    }
                }

                var field = type.GetField(singletonMemberNames[i], BindingFlags.Public | BindingFlags.Static);
                if (field is not null && type.IsAssignableFrom(field.FieldType))
                {
                    var v = field.GetValue(null);
                    if (v is not null)
                    {
                        value = v;
                        return true;
                    }
                }
            }
            catch
            {
                // Ignore static property evaluation errors.
            }
        }

        return false;
    }

    private static bool TrySynthesizeValue(
        Type type,
        string? paramName,
        int depth,
        HashSet<Type> visiting,
        LoadedPreviewBundle? bundle,
        out object? value)
    {
        value = null;
        if (depth > 4) return false;

        var underlying = Nullable.GetUnderlyingType(type);
        if (underlying is not null)
        {
            value = null;
            return true;
        }

        if (type == typeof(string))
        {
            value = !string.IsNullOrWhiteSpace(paramName) ? paramName : string.Empty;
            return true;
        }

        if (type == typeof(CancellationToken))
        {
            value = CancellationToken.None;
            return true;
        }

        if (type == typeof(IServiceProvider))
        {
            value = new DesignTimeServiceProvider(bundle);
            return true;
        }

        if (TryResolveStaticSingleton(type, out var singleton))
        {
            value = singleton;
            return true;
        }

        if (TryCreateDefaultSignal(type, bundle, out var sig))
        {
            value = sig;
            return true;
        }

        if (TryCreateDefaultR3ReactiveValue(type, bundle, out var r3Val))
        {
            value = r3Val;
            return true;
        }

        if (typeof(Delegate).IsAssignableFrom(type))
        {
            if (PreviewDelegateFactory.TryCreate(
                    type,
                    paramName,
                    t => TrySynthesizeValue(t, paramName, depth + 1, new HashSet<Type>(visiting), bundle, out var v) ? v : null,
                    out var del) &&
                del is not null)
            {
                value = del;
                return true;
            }
            value = null;
            return true;
        }

        if (type.IsValueType)
        {
            try
            {
                value = Activator.CreateInstance(type);
                return true;
            }
            catch
            {
                return false;
            }
        }

        if (type.IsArray)
        {
            var elem = type.GetElementType();
            if (elem is not null)
            {
                value = Array.CreateInstance(elem, 0);
                return true;
            }
        }

        // Empty generic collection interfaces (IReadOnlyList<T>, IEnumerable<T>, IList<T>, IDictionary<K,V>)
        if (type.IsGenericType && (type.IsInterface || type.IsAbstract))
        {
            var def = type.GetGenericTypeDefinition();
            var gArgs = type.GetGenericArguments();
            if (gArgs.Length == 1 &&
                (def == typeof(IEnumerable<>) ||
                 def == typeof(IReadOnlyList<>) ||
                 def == typeof(IReadOnlyCollection<>) ||
                 def == typeof(IList<>) ||
                 def == typeof(ICollection<>)))
            {
                value = Activator.CreateInstance(typeof(List<>).MakeGenericType(gArgs[0]));
                return true;
            }
            if (gArgs.Length == 2 &&
                (def == typeof(IReadOnlyDictionary<,>) || def == typeof(IDictionary<,>)))
            {
                value = Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(gArgs[0], gArgs[1]));
                return true;
            }
        }

        if (type.IsInterface || type.IsAbstract)
        {
            // 1. Check indexed concrete implementations across loaded & shared assemblies
            if (bundle is not null &&
                bundle.GetMetadataIndex().ConcreteServiceImplementations.TryGetValue(type, out var concreteImpl) &&
                visiting.Add(type))
            {
                try
                {
                    if (TrySynthesizeValue(concreteImpl, paramName, depth + 1, visiting, bundle, out var implInstance) &&
                        implInstance is not null)
                    {
                        value = implInstance;
                        return true;
                    }
                }
                finally
                {
                    visiting.Remove(type);
                }
            }

            // 2. Fallback to safe DispatchProxy for non-collectible public interfaces so calls never NullReferenceException
            if (type.IsInterface &&
                PreviewInterfaceDispatchProxy.TryCreate(
                    type,
                    t => TrySynthesizeValue(t, null, depth + 1, new HashSet<Type>(), bundle, out var v) ? v : null,
                    out var proxy) &&
                proxy is not null)
            {
                value = proxy;
                return true;
            }

            value = null;
            return true;
        }

        if (!visiting.Add(type))
        {
            value = null;
            return true;
        }

        try
        {
            var defaultCtor = FindBestDefaultConstructor(type);
            if (defaultCtor is not null)
            {
                try
                {
                    value = defaultCtor.Invoke(BuildDefaultArguments(defaultCtor.GetParameters()));
                    return true;
                }
                catch
                {
                    // Fall through to full synthesis.
                }
            }

            var ctors = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .OrderBy(static c => c.GetParameters().Length)
                .ToArray();
            for (var i = 0; i < ctors.Length; i++)
            {
                var ps = ctors[i].GetParameters();
                var args = new object?[ps.Length];
                var ok = true;
                for (var p = 0; p < ps.Length; p++)
                {
                    if (ps[p].HasDefaultValue && (ps[p].DefaultValue is not null || !ShouldSynthesizeNonNullForOptionalParameter(ps[p])))
                    {
                        args[p] = ps[p].DefaultValue;
                    }
                    else if (TrySynthesizeValue(ps[p].ParameterType, ps[p].Name, depth + 1, visiting, bundle, out var argVal))
                    {
                        args[p] = argVal;
                    }
                    else
                    {
                        ok = false;
                        break;
                    }
                }
                if (!ok) continue;

                try
                {
                    value = ctors[i].Invoke(args);
                    return true;
                }
                catch
                {
                    // Try next constructor.
                }
            }

            value = null;
            return true;
        }
        finally
        {
            visiting.Remove(type);
        }
    }

    private sealed class DesignTimeServiceProvider(LoadedPreviewBundle? bundle) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => TrySynthesizeValue(serviceType, null, depth: 0, new HashSet<Type>(), bundle, out var val) ? val : null;
    }

    public static void ApplyThemesToMountedTree(
        LoadedPreviewBundle bundle,
        NodeArena arena,
        NodeId hostRoot,
        WowComponent rootComponent,
        in ResolvedTheme theme,
        StyleSheetCache styleCache)
    {
        ApplyThemesToMountedComponents(bundle, arena, hostRoot, [rootComponent], in theme, styleCache);
    }

    public static void ApplyThemesToMountedComponents(
        LoadedPreviewBundle bundle,
        NodeArena arena,
        NodeId hostRoot,
        IReadOnlyList<WowComponent> components,
        in ResolvedTheme theme,
        StyleSheetCache styleCache)
    {
        if (components.Count == 0) return;

        // Publish ambient theme on the arena so dynamically mounted (@if/@for/slot/tab-switch) IThemeableComponent children style automatically
        ThemeAmbient.Publish(arena, in theme, styleCache);

        // 1. Register full AntDesign / ArcDesign / AntDesign.Mobile / Web3 / X cached stylesheets without redundant ResolveTree passes
        ApplyAllKnownLibraryThemes(bundle, arena, hostRoot, in theme, styleCache);

        // 2. Recursively invoke ApplyTheme on every mounted component and its child components
        var visited = new HashSet<WowComponent>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < components.Count; i++)
        {
            InvokeComponentApplyThemeRecursive(components[i], arena, in theme, styleCache, visited);
        }

        // 3. O(activeScopes) lookup for any active ScopeId in the arena not yet registered
        RegisterActiveScopeStyleSheets(bundle, arena, hostRoot, in theme);

        // 4. Single final pass to settle computed styles across hostRoot (including any PortalOverlayManager layer!)
        StyleResolver.ResolveTree(arena, hostRoot);
    }

    public static void ApplyAllKnownLibraryThemes(
        LoadedPreviewBundle bundle,
        NodeArena arena,
        NodeId hostRoot,
        in ResolvedTheme theme,
        StyleSheetCache styleCache)
    {
        var registries = bundle.GetMetadataIndex().ThemeRegistries;
        for (var i = 0; i < registries.Count; i++)
        {
            var entry = registries[i];
            var ps = entry.Method.GetParameters();
            var args = new object?[ps.Length];

            if (entry.IsRegisterSheetsOnly || entry.IsAdmSignature)
            {
                args[0] = arena;
                args[1] = theme;
                args[2] = styleCache;
                for (var k = 3; k < ps.Length; k++)
                {
                    var pt = UnwrapByRef(ps[k].ParameterType);
                    args[k] = ps[k].HasDefaultValue ? ps[k].DefaultValue : (pt.IsValueType ? Activator.CreateInstance(pt) : null);
                }
            }
            else
            {
                args[0] = arena;
                args[1] = hostRoot;
                args[2] = theme;
                args[3] = styleCache;
                for (var k = 4; k < ps.Length; k++)
                {
                    var pt = UnwrapByRef(ps[k].ParameterType);
                    args[k] = ps[k].HasDefaultValue ? ps[k].DefaultValue : (pt.IsValueType ? Activator.CreateInstance(pt) : null);
                }
            }

            try
            {
                entry.Method.Invoke(null, args);
            }
            catch
            {
                // Ignore optional theme registry mismatches.
            }
        }
    }

    private static void RegisterActiveScopeStyleSheets(
        LoadedPreviewBundle bundle,
        NodeArena arena,
        NodeId hostRoot,
        in ResolvedTheme theme)
    {
        var scopeGenerators = bundle.GetMetadataIndex().ScopeStyleGenerators;
        if (scopeGenerators.Count == 0) return;

        var stack = new Stack<NodeId>(32);
        stack.Push(hostRoot);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (!arena.IsAlive(cur)) continue;
            var scopeId = StyleResolver.GetNodeScope(arena, cur);
            if (scopeId != 0 &&
                !StyleResolver.HasScopedStyleSheet(arena, scopeId) &&
                scopeGenerators.TryGetValue(scopeId, out var gen))
            {
                try
                {
                    var tokenVal = TryConstructComponentToken(gen.TokenType, in theme);
                    if (tokenVal is not null && gen.GenerateStylesMethod.Invoke(null, [tokenVal]) is ResolvedStyleSheet resolved)
                    {
                        if (resolved.IsScoped)
                        {
                            StyleResolver.RegisterScopedStyleSheet(arena, resolved);
                        }
                        else
                        {
                            StyleResolver.AddGlobalStyleSheet(arena, resolved);
                        }
                    }
                }
                catch
                {
                    // Ignore optional stylesheet generation errors for custom token types.
                }
            }

            var child = arena.GetTopology(cur).FirstChild;
            while (!child.IsNone)
            {
                stack.Push(child);
                child = arena.GetTopology(child).NextSibling;
            }
        }
    }

    private static void InvokeComponentApplyThemeRecursive(
        WowComponent component,
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        HashSet<WowComponent> visited)
    {
        if (!visited.Add(component)) return;

        if (component is IThemeableComponent themeable)
        {
            try
            {
                themeable.ApplyTheme(arena, in theme, cache);
            }
            catch
            {
                // Ignore custom component theme exceptions during preview.
            }
        }
        else
        {
            var type = component.GetType();
            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance);
            MethodInfo? standardOverload = null;
            MethodInfo? customTokenOverload = null;

            for (var i = 0; i < methods.Length; i++)
            {
                var m = methods[i];
                if (!string.Equals(m.Name, "ApplyTheme", StringComparison.Ordinal)) continue;
                var ps = m.GetParameters();
                if (ps.Length == 3 &&
                    ps[0].ParameterType == typeof(NodeArena) &&
                    UnwrapByRef(ps[1].ParameterType) == typeof(ResolvedTheme) &&
                    ps[2].ParameterType == typeof(StyleSheetCache))
                {
                    standardOverload = m;
                    break;
                }
                if (ps.Length >= 4 &&
                    ps[0].ParameterType == typeof(NodeArena) &&
                    UnwrapByRef(ps[1].ParameterType) == typeof(ResolvedTheme) &&
                    ps[3].ParameterType == typeof(StyleSheetCache))
                {
                    customTokenOverload = m;
                }
            }

            if (standardOverload is not null)
            {
                try
                {
                    standardOverload.Invoke(component, [arena, theme, cache]);
                }
                catch
                {
                    // Ignore custom component theme exceptions during preview.
                }
            }
            else if (customTokenOverload is not null)
            {
                try
                {
                    var ps = customTokenOverload.GetParameters();
                    var tokenType = UnwrapByRef(ps[2].ParameterType);
                    var tokenVal = TryConstructComponentToken(tokenType, in theme);
                    if (tokenVal is not null)
                    {
                        var args = new object?[ps.Length];
                        args[0] = arena;
                        args[1] = theme;
                        args[2] = tokenVal;
                        args[3] = cache;
                        for (var k = 4; k < ps.Length; k++)
                        {
                            args[k] = ps[k].HasDefaultValue ? ps[k].DefaultValue : 0u;
                        }
                        customTokenOverload.Invoke(component, args);
                    }
                }
                catch
                {
                    // Ignore custom token construction mismatches.
                }
            }
        }

        var children = component.MountedChildren;
        for (var i = 0; i < children.Count; i++)
        {
            InvokeComponentApplyThemeRecursive(children[i], arena, in theme, cache, visited);
        }
    }

    public static object? TryConstructComponentTokenPublic(Type tokenType, in ResolvedTheme theme)
        => TryConstructComponentToken(tokenType, in theme);

    private static object? TryConstructComponentToken(Type tokenType, in ResolvedTheme theme)
    {
        if (tokenType == typeof(AliasToken)) return theme.Alias;
        if (tokenType == typeof(MapToken)) return theme.Alias.Map;
        if (tokenType == typeof(SeedToken)) return theme.Alias.Map.Seed;

        var fromAlias = tokenType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m =>
                string.Equals(m.Name, "FromAlias", StringComparison.Ordinal) &&
                m.GetParameters().Length >= 1 &&
                UnwrapByRef(m.GetParameters()[0].ParameterType) == typeof(AliasToken));
        if (fromAlias is not null)
        {
            var ps = fromAlias.GetParameters();
            var args = new object?[ps.Length];
            args[0] = theme.Alias;
            for (var i = 1; i < ps.Length; i++)
            {
                var pt = UnwrapByRef(ps[i].ParameterType);
                args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : (pt.IsValueType ? Activator.CreateInstance(pt) : null);
            }
            return fromAlias.Invoke(null, args);
        }

        return tokenType.IsValueType ? Activator.CreateInstance(tokenType) : null;
    }

    private static Type UnwrapByRef(Type t) => t.IsByRef ? t.GetElementType() ?? t : t;

    private static bool CanConstructDesignTime(Type type)
        => !type.IsAbstract && !type.ContainsGenericParameters &&
           type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Length > 0;

    private static ConstructorInfo? FindBestDefaultConstructor(Type type)
    {
        var ctors = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        ConstructorInfo? best = null;
        for (var i = 0; i < ctors.Length; i++)
        {
            var c = ctors[i];
            var ps = c.GetParameters();
            if (!AllParametersOptionalOrEmpty(ps)) continue;
            if (best is null || ps.Length < best.GetParameters().Length)
            {
                best = c;
            }
        }
        return best;
    }

    private static bool AllParametersOptionalOrEmpty(ParameterInfo[] parameters)
    {
        for (var i = 0; i < parameters.Length; i++)
        {
            if (!parameters[i].IsOptional && !parameters[i].HasDefaultValue)
            {
                return false;
            }
        }
        return true;
    }

    private static object?[] BuildDefaultArguments(ParameterInfo[] parameters)
    {
        if (parameters.Length == 0) return Array.Empty<object?>();
        var args = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i];
            if (p.ParameterType == typeof(TimeProvider))
            {
                args[i] = TimeProvider.System;
            }
            else
            {
                args[i] = p.HasDefaultValue
                    ? p.DefaultValue
                    : (p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null);
            }
        }
        return args;
    }

    private static List<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return [.. assembly.GetTypes()];
        }
        catch (ReflectionTypeLoadException ex)
        {
            var list = new List<Type>(ex.Types.Length);
            for (var i = 0; i < ex.Types.Length; i++)
            {
                if (ex.Types[i] is { } t) list.Add(t);
            }
            return list;
        }
    }
}

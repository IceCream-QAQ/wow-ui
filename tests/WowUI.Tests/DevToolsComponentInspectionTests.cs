extern alias WowUiCompiler;

using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using WowUI.AntDesign;
using WowUI.AntDesign.Mobile;
using WowUI.ArcDesign;
using WowUI.Compiler.Core;
using WowUI.Core;
using WowUI.Demo.Shared;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Style;
using Xunit;

using WowUiGeneratorSteps = WowUiCompiler::WowUI.Compiler.WowUiGeneratorSteps;
using WowUiSourceGenerator = WowUiCompiler::WowUI.Compiler.WowUiSourceGenerator;

namespace WowUI.Tests;

[CollectionDefinition(nameof(DevToolsFeatureSwitchGroup))]
public sealed class DevToolsFeatureSwitchGroup;

[Collection(nameof(DevToolsFeatureSwitchGroup))]
public sealed class DevToolsComponentInspectionTests
{
    private sealed class InMemoryAdditionalText(string path, string text) : AdditionalText
    {
        private readonly SourceText _sourceText = SourceText.From(text, Encoding.UTF8);

        public override string Path { get; } = path;

        public override SourceText? GetText(CancellationToken cancellationToken = default) => _sourceText;
    }

    private static MetadataReference[] GetCoreMetadataReferences()
    {
        var trustedAssemblies = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        var refs = new List<MetadataReference>(trustedAssemblies.Length + 8);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in trustedAssemblies)
        {
            if (seen.Add(path) && File.Exists(path))
            {
                refs.Add(MetadataReference.CreateFromFile(path));
            }
        }

        Type[] anchorTypes =
        [
            typeof(NodeArena),
            typeof(ReactiveScheduler),
            typeof(AliasToken),
            typeof(LayoutStyleTable),
            typeof(AntButton)
        ];

        foreach (var t in anchorTypes)
        {
            var loc = t.Assembly.Location;
            if (!string.IsNullOrEmpty(loc) && seen.Add(loc) && File.Exists(loc))
            {
                refs.Add(MetadataReference.CreateFromFile(loc));
            }
        }

        return refs.ToArray();
    }

    private static CSharpCompilation CreateTestCompilation(params (string FileName, string Code)[] trees)
    {
        var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var syntaxTrees = new SyntaxTree[trees.Length];
        for (var i = 0; i < trees.Length; i++)
        {
            syntaxTrees[i] = CSharpSyntaxTree.ParseText(trees[i].Code, parseOpts, path: trees[i].FileName);
        }

        return CSharpCompilation.Create(
            assemblyName: "DevToolsInspectionTestAssembly",
            syntaxTrees: syntaxTrees,
            references: GetCoreMetadataReferences(),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static IncrementalStepRunReason[] GetStepReasons(GeneratorRunResult runResult, string stepName)
    {
        Assert.True(runResult.TrackedSteps.TryGetValue(stepName, out var steps), $"Tracked step '{stepName}' not found.");
        return steps
            .SelectMany(static s => s.Outputs)
            .Select(static o => o.Reason)
            .ToArray();
    }

    [Fact]
    public void AntButton_ImplementsZeroReflectionInspectableContract_AndMutatesMountedArenaReactively()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arena = new NodeArena();
        var root = arena.CreateNode(ElementTag.Root, "Root");

        using var btn = new AntButton { Text = "Deploy" };
        btn.Mount(arena, root);

        var inspectable = Assert.IsAssignableFrom<IDevToolsInspectableComponent>(btn);
        Assert.Equal("AntButton", inspectable.DevToolsComponentName);
        Assert.NotNull(inspectable.DevToolsSourceFile);
        Assert.EndsWith("AntButton.wowui", inspectable.DevToolsSourceFile!, StringComparison.OrdinalIgnoreCase);
        Assert.True(inspectable.DevToolsSourceLine >= 1);

        var props = new List<DevToolsComponentProperty>();
        inspectable.CollectDevToolsProperties(props);

        var typeProp = Assert.Single(props, p => p.Name == "Type");
        Assert.Equal(DevToolsPropertyEditorKind.Enum, typeProp.EditorKind);
        Assert.Equal("Default", typeProp.Value);
        Assert.False(typeProp.IsReadOnly);
        Assert.False(typeProp.IsModified);
        Assert.NotNull(typeProp.EnumOptions);
        Assert.Equal(["Default", "Primary", "Dashed", "Text", "Link"], typeProp.EnumOptions);

        var disabledProp = Assert.Single(props, p => p.Name == "Disabled");
        Assert.Equal(DevToolsPropertyEditorKind.Bool, disabledProp.EditorKind);
        Assert.Equal("False", disabledProp.Value);
        Assert.False(disabledProp.IsReadOnly);

        var loadingProp = Assert.Single(props, p => p.Name == "Loading");
        Assert.Equal(DevToolsPropertyEditorKind.Bool, loadingProp.EditorKind);
        Assert.Equal("False", loadingProp.Value);

        var textProp = Assert.Single(props, p => p.Name == "Text");
        Assert.Equal(DevToolsPropertyEditorKind.String, textProp.EditorKind);
        Assert.Equal("Deploy", textProp.Value);

        var onClickProp = Assert.Single(props, p => p.Name == "OnClick");
        Assert.Equal(DevToolsPropertyEditorKind.ReadOnly, onClickProp.EditorKind);
        Assert.True(onClickProp.IsReadOnly);
        Assert.Equal("(Action?)", onClickProp.Value);

        // Mutate Type (case-insensitive enum matching) and Disabled live while mounted in NodeArena
        Assert.True(inspectable.TrySetDevToolsProperty("Type", "primary", out var typeErr));
        Assert.Null(typeErr);
        Assert.Equal(AntButtonType.Primary, btn.Type);
        Assert.True(arena.HasClassAtom(btn.RootNode, CssAtomRegistry.Intern("ant-btn-primary")));

        Assert.True(inspectable.TrySetDevToolsProperty("Disabled", "true", out var disabledErr));
        Assert.Null(disabledErr);
        Assert.True(btn.Disabled);
        Assert.True((arena.GetState(btn.RootNode) & ElementStateFlags.Disabled) != 0);

        Assert.True(inspectable.TrySetDevToolsProperty("Loading", "1", out var loadingErr));
        Assert.Null(loadingErr);
        Assert.True(btn.Loading);

        // Read-only and invalid updates fail gracefully with descriptive errors
        Assert.False(inspectable.TrySetDevToolsProperty("OnClick", "noop", out var roErr));
        Assert.False(string.IsNullOrWhiteSpace(roErr));

        Assert.False(inspectable.TrySetDevToolsProperty("Type", "NonExistentVariant", out var badEnumErr));
        Assert.False(string.IsNullOrWhiteSpace(badEnumErr));
        Assert.Equal(AntButtonType.Primary, btn.Type);

        // Re-collecting reflects updated values and IsModified flags
        props.Clear();
        inspectable.CollectDevToolsProperties(props);
        var updatedType = Assert.Single(props, p => p.Name == "Type");
        Assert.Equal("Primary", updatedType.Value);
        Assert.True(updatedType.IsModified);

        var updatedDisabled = Assert.Single(props, p => p.Name == "Disabled");
        Assert.Equal("True", updatedDisabled.Value);
        Assert.True(updatedDisabled.IsModified);
    }

    [Fact]
    public void ArcButton_InlineComponentParams_ExposeDefaultsAndReactivelyUpdateMountedDom()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arena = new NodeArena();
        var root = arena.CreateNode(ElementTag.Root, "Root");

        using var btn = new ArcButton { Text = "Save" };
        btn.Mount(arena, root);

        var inspectable = Assert.IsAssignableFrom<IDevToolsInspectableComponent>(btn);
        Assert.Equal("ArcButton", inspectable.DevToolsComponentName);

        var props = new List<DevToolsComponentProperty>();
        inspectable.CollectDevToolsProperties(props);

        var variantProp = Assert.Single(props, p => p.Name == "Variant");
        Assert.Equal("@param", variantProp.Category);
        Assert.Equal(DevToolsPropertyEditorKind.Enum, variantProp.EditorKind);
        Assert.Equal("Default", variantProp.Value);
        Assert.Equal("ArcButtonVariant.Default", variantProp.DefaultValue);
        Assert.Contains("Danger", variantProp.EnumOptions!);

        Assert.True(inspectable.TrySetDevToolsProperty("Variant", "Danger", out var err1));
        Assert.Null(err1);
        Assert.True(inspectable.TrySetDevToolsProperty("Disabled", "true", out var err2));
        Assert.Null(err2);
        scheduler.FlushFrame();

        Assert.Equal(ArcButtonVariant.Danger, btn.Variant);
        Assert.True(btn.Disabled);
        Assert.True(arena.HasClassAtom(btn.RootNode, CssAtomRegistry.Intern("arc-btn-danger")));
        Assert.True((arena.GetState(btn.RootNode) & ElementStateFlags.Disabled) != 0);
    }

    [Fact]
    public void NullableScalarsColorsEnumsAndPxFloats_RoundTripAndReportValidationErrors()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arena = new NodeArena();
        var root = arena.CreateNode(ElementTag.Root, "Root");

        using var badge = new AdmBadge();
        using var sider = new AntLayoutSider();
        badge.Mount(arena, root);
        sider.Mount(arena, root);

        var badgeInsp = Assert.IsAssignableFrom<IDevToolsInspectableComponent>(badge);
        var siderInsp = Assert.IsAssignableFrom<IDevToolsInspectableComponent>(sider);

        var badgeProps = new List<DevToolsComponentProperty>();
        badgeInsp.CollectDevToolsProperties(badgeProps);

        var countProp = Assert.Single(badgeProps, p => p.Name == "Count");
        Assert.Equal(DevToolsPropertyEditorKind.Integer, countProp.EditorKind);
        Assert.Equal("(null)", countProp.Value);

        var colorProp = Assert.Single(badgeProps, p => p.Name == "Color");
        Assert.Equal(DevToolsPropertyEditorKind.Color, colorProp.EditorKind);
        Assert.Equal("(null)", colorProp.Value);

        // Set int? and ColorRgba?, then clear back to null
        Assert.True(badgeInsp.TrySetDevToolsProperty("Count", "42", out var err));
        Assert.Null(err);
        Assert.Equal(42, badge.Count);

        Assert.True(badgeInsp.TrySetDevToolsProperty("Color", "#FF4D4F", out err));
        Assert.Null(err);
        Assert.Equal(ColorRgba.FromHex("#FF4D4F"), badge.Color);

        badgeProps.Clear();
        badgeInsp.CollectDevToolsProperties(badgeProps);
        Assert.Equal("42", Assert.Single(badgeProps, p => p.Name == "Count").Value);
        Assert.Equal("#FF4D4F", Assert.Single(badgeProps, p => p.Name == "Color").Value);

        Assert.True(badgeInsp.TrySetDevToolsProperty("Count", "", out err));
        Assert.Null(err);
        Assert.Null(badge.Count);

        Assert.True(badgeInsp.TrySetDevToolsProperty("Color", "(null)", out err));
        Assert.Null(err);
        Assert.Null(badge.Color);

        // Float "24px" suffix tolerance + nullable bool? + nullable Enum? on AntLayoutSider
        var siderProps = new List<DevToolsComponentProperty>();
        siderInsp.CollectDevToolsProperties(siderProps);

        var bpProp = Assert.Single(siderProps, p => p.Name == "Breakpoint");
        Assert.Equal(DevToolsPropertyEditorKind.Enum, bpProp.EditorKind);
        Assert.Equal("(null)", bpProp.Value);
        Assert.NotNull(bpProp.EnumOptions);
        Assert.NotEmpty(bpProp.EnumOptions!);

        var collapsedProp = Assert.Single(siderProps, p => p.Name == "Collapsed");
        Assert.Equal(DevToolsPropertyEditorKind.Bool, collapsedProp.EditorKind);
        Assert.Equal("(null)", collapsedProp.Value);

        Assert.True(siderInsp.TrySetDevToolsProperty("Width", "264px", out err));
        Assert.Null(err);
        Assert.Equal(264f, sider.Width);

        var targetBp = bpProp.EnumOptions![0];
        Assert.True(siderInsp.TrySetDevToolsProperty("Breakpoint", targetBp, out err));
        Assert.Null(err);
        Assert.NotNull(sider.Breakpoint);

        Assert.True(siderInsp.TrySetDevToolsProperty("Breakpoint", "null", out err));
        Assert.Null(err);
        Assert.Null(sider.Breakpoint);

        Assert.True(siderInsp.TrySetDevToolsProperty("Collapsed", "false", out err));
        Assert.Null(err);
        Assert.Equal(false, sider.Collapsed);

        Assert.True(siderInsp.TrySetDevToolsProperty("Collapsed", "", out err));
        Assert.Null(err);
        Assert.Null(sider.Collapsed);

        // Invalid parse attempts return descriptive errors without corrupting values
        Assert.False(badgeInsp.TrySetDevToolsProperty("MaxCount", "not-an-int", out var intErr));
        Assert.Contains("MaxCount", intErr!, StringComparison.Ordinal);

        Assert.False(siderInsp.TrySetDevToolsProperty("Width", "bad-float", out var floatErr));
        Assert.Contains("Width", floatErr!, StringComparison.Ordinal);
        Assert.Equal(264f, sider.Width);

        Assert.False(badgeInsp.TrySetDevToolsProperty("Color", "not-a-valid-color-123", out var colorErr));
        Assert.Contains("Color", colorErr!, StringComparison.Ordinal);

        Assert.False(badgeInsp.TrySetDevToolsProperty("DoesNotExist", "1", out var unknownErr));
        Assert.Contains("DoesNotExist", unknownErr!, StringComparison.Ordinal);
    }

    [Fact]
    public void TopLevelScriptSignals_AreExposedAndMutatedWithoutReflection()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arena = new NodeArena();
        var root = arena.CreateNode(ElementTag.Root, "Root");

        using var demo = new BindingsDemo();
        demo.Mount(arena, root);

        var inspectable = Assert.IsAssignableFrom<IDevToolsInspectableComponent>(demo);
        var props = new List<DevToolsComponentProperty>();
        inspectable.CollectDevToolsProperties(props);

        var userProp = Assert.Single(props, p => p.Name == "UserName");
        Assert.Equal("Signal", userProp.Category);
        Assert.Equal(DevToolsPropertyEditorKind.String, userProp.EditorKind);
        Assert.Equal("Alice", userProp.Value);

        var ageProp = Assert.Single(props, p => p.Name == "Age");
        Assert.Equal("Signal", ageProp.Category);
        Assert.Equal(DevToolsPropertyEditorKind.Integer, ageProp.EditorKind);
        Assert.Equal("30", ageProp.Value);

        var widthProp = Assert.Single(props, p => p.Name == "BoxWidth");
        Assert.Equal("Signal", widthProp.Category);
        Assert.Equal(DevToolsPropertyEditorKind.Float, widthProp.EditorKind);
        Assert.Equal("180", widthProp.Value);

        var bgProp = Assert.Single(props, p => p.Name == "BoxBg");
        Assert.Equal("Signal", bgProp.Category);
        Assert.Equal(DevToolsPropertyEditorKind.Color, bgProp.EditorKind);
        Assert.Equal("#1677FF", bgProp.Value);

        Assert.True(inspectable.TrySetDevToolsProperty("UserName", "Grace", out var err));
        Assert.Null(err);
        Assert.Equal("Grace", demo.UserName.Value);

        Assert.True(inspectable.TrySetDevToolsProperty("Age", "37", out err));
        Assert.Null(err);
        Assert.Equal(37, demo.Age.Value);

        Assert.True(inspectable.TrySetDevToolsProperty("BoxWidth", "24px", out err));
        Assert.Null(err);
        Assert.Equal(24f, demo.BoxWidth.Value);

        Assert.True(inspectable.TrySetDevToolsProperty("BoxBg", "#52C41A", out err));
        Assert.Null(err);
        Assert.Equal(ColorRgba.FromHex("#52C41A"), demo.BoxBg.Value);
    }

    [Fact]
    public void WowDevToolsFeature_DisableSwitch_SuppressesSourceFilePropertyCollectionAndMutation()
    {
        AppContext.TryGetSwitch(WowDevToolsFeature.SwitchName, out var hadExplicit);
        var previousEnabled = WowDevToolsFeature.IsSupported;
        try
        {
            AppContext.SetSwitch(WowDevToolsFeature.SwitchName, false);
            Assert.False(WowDevToolsFeature.IsSupported);

            using var btn = new AntButton { Text = "Guarded" };
            var inspectable = (IDevToolsInspectableComponent)btn;

            Assert.Null(inspectable.DevToolsSourceFile);

            var props = new List<DevToolsComponentProperty>();
            inspectable.CollectDevToolsProperties(props);
            Assert.Empty(props);

            Assert.False(inspectable.TrySetDevToolsProperty("Disabled", "true", out var err));
            Assert.Null(err);
            Assert.False(btn.Disabled);
        }
        finally
        {
            AppContext.SetSwitch(WowDevToolsFeature.SwitchName, hadExplicit ? previousEnabled : true);
        }
    }

    [Fact]
    public void WowUiCodeEmitter_DefaultEmitDevToolsMetadataFalse_PreservesExactBackwardCompatibleOutput()
    {
        const string source = """
            @namespace Inspector.Snapshot
            @using System
            @using WowUI.Core
            @using WowUI.Reactive
            @using WowUI.Style

            @component InspectorProbe<TPayload>(
                bool Active = true,
                int Count = 10,
                float Spacing = 16f,
                string Title = "Probe",
                ColorRgba Accent = default,
                ProbeTone Tone = ProbeTone.Info,
                ProbeTone? OptionalTone = null,
                TPayload? Payload = default,
                Action? OnTap = null,
                WowSlot? FooterSlot = null
            ) {
                private static readonly Signal<int> IgnoredStatic = new(99);
                // Signal<int> IgnoredComment = new(1);
                private const string IgnoredLiteral = "Signal<int> IgnoredInString = new(2);";
                public sealed record NestedRecord(Signal<bool> IgnoredRecordParam);

                private readonly Signal<int> _clicks = new(3);
                public Signal<ProbeTone> LiveTone { get; } = new(ProbeTone.Success);

                private void LocalMethod()
                {
                    Signal<int> localOnly = new(0);
                    _ = localOnly.Value + IgnoredStatic.Value + IgnoredLiteral.Length;
                }

                return (
                    <div class="probe">
                        <text>{Title}: {_clicks.Value}</text>
                    </div>
                );
            }
            """;

        var doc = WowUiParser.Parse("C:/app/InspectorProbe.wowui", source);
        Assert.Empty(doc.Diagnostics);

        var defaultNullCode = WowUiCodeEmitter.EmitComponentCode(doc);
        var defaultFalseCode = WowUiCodeEmitter.EmitComponentCode(doc, new WowUiEmitOptions { EmitDevToolsMetadata = false });
        Assert.Equal(defaultNullCode, defaultFalseCode);
        Assert.DoesNotContain("IDevToolsInspectableComponent", defaultNullCode, StringComparison.Ordinal);
        Assert.DoesNotContain("CollectDevToolsProperties", defaultNullCode, StringComparison.Ordinal);
        Assert.DoesNotContain("TrySetDevToolsProperty", defaultNullCode, StringComparison.Ordinal);

        var devToolsCode = WowUiCodeEmitter.EmitComponentCode(
            doc,
            new WowUiEmitOptions
            {
                EmitDevToolsMetadata = true,
                KnownEnumTypes = new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["ProbeTone"] = ["Info", "Success", "Warning", "Error"],
                    ["Inspector.Snapshot.ProbeTone"] = ["Info", "Success", "Warning", "Error"]
                }
            });

        Assert.Contains("global::WowUI.Core.IDevToolsInspectableComponent", devToolsCode, StringComparison.Ordinal);
        Assert.Contains("if (!global::WowUI.Core.WowDevToolsFeature.IsSupported || destination is null) return;", devToolsCode, StringComparison.Ordinal);
        Assert.Contains("if (!global::WowUI.Core.WowDevToolsFeature.IsSupported) { error = null; return false; }", devToolsCode, StringComparison.Ordinal);
        Assert.Contains("\"_clicks\"", devToolsCode, StringComparison.Ordinal);
        Assert.Contains("\"LiveTone\"", devToolsCode, StringComparison.Ordinal);
        Assert.DoesNotContain("\"IgnoredStatic\"", devToolsCode, StringComparison.Ordinal);
        Assert.DoesNotContain("\"IgnoredComment\"", devToolsCode, StringComparison.Ordinal);
        Assert.DoesNotContain("\"IgnoredInString\"", devToolsCode, StringComparison.Ordinal);
        Assert.DoesNotContain("\"IgnoredRecordParam\"", devToolsCode, StringComparison.Ordinal);
        Assert.DoesNotContain("\"localOnly\"", devToolsCode, StringComparison.Ordinal);

        // Compile the emitted C# with Roslyn against real WowUI references to verify 0 errors and 0 warnings
        const string enumCs = """
            namespace Inspector.Snapshot;
            public enum ProbeTone { Info, Success, Warning, Error }
            """;

        var comp = CreateTestCompilation(
            ("ProbeTone.cs", enumCs),
            ("InspectorProbe.g.cs", devToolsCode));

        var errorsAndWarnings = comp.GetDiagnostics()
            .Where(d => d.Severity >= DiagnosticSeverity.Warning)
            .ToArray();
        Assert.Empty(errorsAndWarnings);
    }

    [Fact]
    public void WowUiSourceGenerator_EnumSlicing_UnrelatedEnumEditHitsCacheWhileReferencedEnumEditRegeneratesOnlyDependentComponent()
    {
        const string cardWithEnum = """
            @namespace EnumCacheSuite
            @component StatusCard(CardStatus Status = CardStatus.Idle) {
                return (<div><text>{Status}</text></div>);
            }
            """;

        const string plainCard = """
            @namespace EnumCacheSuite
            @component PlainCard(string Label = "Plain") {
                return (<div><text>{Label}</text></div>);
            }
            """;

        const string statusEnumV1 = "namespace EnumCacheSuite { public enum CardStatus { Idle, Running } }";
        const string statusEnumV2 = "namespace EnumCacheSuite { public enum CardStatus { Idle, Running, Completed } }";
        const string unrelatedEnumV1 = "namespace EnumCacheSuite { public enum UnrelatedMode { Fast, Slow } }";
        const string unrelatedEnumV2 = "namespace EnumCacheSuite { public enum UnrelatedMode { Fast, Slow, Turbo } }";

        var comp1 = CreateTestCompilation(
            ("CardStatus.cs", statusEnumV1),
            ("UnrelatedMode.cs", unrelatedEnumV1));

        var parseOpts = (CSharpParseOptions)comp1.SyntaxTrees[0].Options;
        var driverOpts = new GeneratorDriverOptions(
            disabledOutputs: IncrementalGeneratorOutputKind.None,
            trackIncrementalGeneratorSteps: true);

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new WowUiSourceGenerator().AsSourceGenerator()],
            additionalTexts:
            [
                new InMemoryAdditionalText("StatusCard.wowui", cardWithEnum),
                new InMemoryAdditionalText("PlainCard.wowui", plainCard)
            ],
            parseOptions: parseOpts,
            driverOptions: driverOpts);

        // Run 1: Initial compilation -> both New, 0 diagnostics
        driver = driver.RunGeneratorsAndUpdateCompilation(comp1, out var outComp1, out var genDiags1);
        Assert.Empty(genDiags1);
        Assert.Empty(outComp1.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var run1 = driver.GetRunResult().Results[0];
        Assert.Equal([IncrementalStepRunReason.New, IncrementalStepRunReason.New], GetStepReasons(run1, WowUiGeneratorSteps.EmittedOutput));
        Assert.Contains("\"Running\"", run1.GeneratedSources[0].SourceText.ToString(), StringComparison.Ordinal);

        // Run 2: Edit UnrelatedMode enum -> ScopedInput cuts off, so BOTH StatusCard and PlainCard stay 100% Cached!
        var comp2 = comp1.ReplaceSyntaxTree(
            comp1.SyntaxTrees[1],
            CSharpSyntaxTree.ParseText(unrelatedEnumV2, parseOpts, path: "UnrelatedMode.cs"));
        driver = driver.RunGeneratorsAndUpdateCompilation(comp2, out var outComp2, out var genDiags2);
        Assert.Empty(genDiags2);
        Assert.Empty(outComp2.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var run2 = driver.GetRunResult().Results[0];
        Assert.Equal([IncrementalStepRunReason.Cached, IncrementalStepRunReason.Cached], GetStepReasons(run2, WowUiGeneratorSteps.EmittedOutput));

        // Run 3: Add "Completed" member to CardStatus -> StatusCard regenerates with "Completed", while PlainCard stays Cached!
        var comp3 = comp2.ReplaceSyntaxTree(
            comp2.SyntaxTrees[0],
            CSharpSyntaxTree.ParseText(statusEnumV2, parseOpts, path: "CardStatus.cs"));
        driver = driver.RunGeneratorsAndUpdateCompilation(comp3, out var outComp3, out var genDiags3);
        Assert.Empty(genDiags3);
        Assert.Empty(outComp3.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var run3 = driver.GetRunResult().Results[0];
        Assert.Equal([IncrementalStepRunReason.Modified, IncrementalStepRunReason.Cached], GetStepReasons(run3, WowUiGeneratorSteps.EmittedOutput));
        Assert.Contains("\"Completed\"", run3.GeneratedSources[0].SourceText.ToString(), StringComparison.Ordinal);
    }
}

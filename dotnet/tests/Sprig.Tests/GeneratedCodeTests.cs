#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Basic.Reference.Assemblies;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Sprig.Tests
{
    /// <summary>Generated code compiles as C# 5 against Sprig and Bonsai.Sprig (bonsai.sgen's CompilerTestHelper pattern).</summary>
    [TestClass]
    public class GeneratedCodeTests
    {
        static readonly string Root = FindRoot();

        static string FindRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "sprig.toml"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
        }

        static void CompileAsCSharp5(params string[] files)
        {
            var options = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.CSharp5);
            var trees = files.Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), options, f)).ToArray();
            var references = new[]
            {
                typeof(RpcServer).Assembly,                         // Sprig
                typeof(Sprig.ZeroMQ.ZmqServerTransport).Assembly,   // Sprig.ZeroMQ
                typeof(Bonsai.Sprig.Reply).Assembly,                // Bonsai.Sprig
                typeof(Bonsai.Combinator).Assembly,                 // Bonsai.Core
                typeof(Newtonsoft.Json.JsonConvert).Assembly,
                typeof(System.Reactive.Linq.Observable).Assembly,
            }.Select(a => (MetadataReference)MetadataReference.CreateFromFile(a.Location)).ToList();
            references.AddRange(Net80.References.All);
            var compilation = CSharpCompilation.Create("Generated", trees, references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using (var stream = new MemoryStream())
            {
                var result = compilation.Emit(stream);
                var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()).ToList();
                Assert.IsTrue(result.Success, string.Join(Environment.NewLine, errors));
            }
        }

        [TestMethod]
        public void ExampleProtocolsCompileAsCSharp5()
        {
            var extensions = Path.Combine(Root, "examples", "bonsai", "Extensions");
            CompileAsCSharp5(Directory.GetFiles(extensions, "*.Generated.cs"));
        }

        [TestMethod]
        public void ExampleOperatorsCompileAsCSharp5()
        {
            CompileAsCSharp5(Directory.GetFiles(Path.Combine(Root, "examples", "bonsai", "Extensions"), "*.cs"));
        }

        [TestMethod]
        public void NewerSyntaxIsRefused()
        {
            var file = Path.Combine(Path.GetTempPath(), "sprig_csharp6.cs");
            File.WriteAllText(file, "class A { int B => 1; }");
            Assert.ThrowsException<AssertFailedException>(() => CompileAsCSharp5(file), "the helper must catch C# 6+");
        }
    }
}
#endif

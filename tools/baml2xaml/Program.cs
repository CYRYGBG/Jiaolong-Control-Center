// Converts the compiled XAML (.baml) files of an assembly back into .xaml files.
//   baml2xaml <assembly path> <directory with .baml files>
// Every .baml file is written next to itself as .xaml (the .baml file is left in place).
using ICSharpCode.BamlDecompiler;
using ICSharpCode.Decompiler.Metadata;
using System.Reflection;

var assemblyPath = args[0];
var folder = args[1];
// Missing references (e.g. PowerShell's own assemblies) must not stop the conversion.
var resolver = new UniversalAssemblyResolver(assemblyPath, false, ".NETCoreApp,Version=v6.0");
var decompiler = new XamlDecompiler(assemblyPath, resolver, new BamlDecompilerSettings());
foreach (var baml in Directory.GetFiles(folder, "*.baml", SearchOption.AllDirectories))
{
    using var stream = File.OpenRead(baml);
    var result = decompiler.Decompile(stream);
    var xml = result.Xaml;
    var target = Path.ChangeExtension(baml, ".xaml");
    File.WriteAllText(target, xml.ToString());
    var references = string.Join(", ", result.AssemblyReferences.Select(r => r).Distinct());
    Console.WriteLine($"{Path.GetRelativePath(folder, baml),40} -> {new FileInfo(target).Length,7} bytes   refs: {references}");
}

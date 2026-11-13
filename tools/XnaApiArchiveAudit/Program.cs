using System.Text;
using System.Text.Json;
using Mono.Cecil;

var root = args.Length > 0 ? Path.GetFullPath(args[0]) : @"D:\indie-game-archive";
var output = args.Length > 1 ? Path.GetFullPath(args[1]) : @"D:\indie-build-cache\XnaApiAudit";
if (!Directory.Exists(root)) { Console.Error.WriteLine("Missing archive: " + root); return 2; }
Directory.CreateDirectory(output);
var rows = new List<Row>();
var errors = new List<string>();
var dedup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
var dirs = Directory.EnumerateDirectories(root).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
foreach (var gameDir in dirs) {
  string game = Path.GetFileName(gameDir);
  int scanned = 0;
  try {
    foreach (var file in Directory.EnumerateFiles(gameDir, "*.dll", SearchOption.AllDirectories).Concat(Directory.EnumerateFiles(gameDir, "*.exe", SearchOption.AllDirectories))) {
      // Skip generated binaries and test copies; keep original root and package DLLs.
      var relative = Path.GetRelativePath(gameDir, file);
      var segments = relative.Split(Path.DirectorySeparatorChar);
      if (segments.Any(s => new[] {"bin","obj","XnaRedirect-Test","XnaRedirect-Patched","XnaRedirect-Test-Patched","packages","node_modules",".git"}.Contains(s, StringComparer.OrdinalIgnoreCase))) continue;
      try {
        using var asm = AssemblyDefinition.ReadAssembly(file, new ReaderParameters { ReadingMode = ReadingMode.Deferred, ReadSymbols = false, InMemory = false });
        scanned++;
        string assembly = asm.Name.Name;
        var token = asm.Name.PublicKeyToken;
        bool signed = token is { Length: > 0 };
        foreach (var reference in asm.MainModule.AssemblyReferences) {
          if (reference.Name.StartsWith("Microsoft.Xna.Framework", StringComparison.OrdinalIgnoreCase)) Add("XNA assembly", reference.Name, "Dependency", "XNA reference; not necessarily a used API");
          if (reference.Name.StartsWith("DigitalRune", StringComparison.OrdinalIgnoreCase)) Add("DigitalRune dependency", reference.FullName, "Dependency", "May depend indirectly on XNA APIs");
          if (reference.Name.Contains("SunBurn", StringComparison.OrdinalIgnoreCase) || reference.Name.Contains("SynapseGaming", StringComparison.OrdinalIgnoreCase)) Add("SunBurn dependency", reference.FullName, "Dependency", "May depend indirectly on XNA APIs");
        }
        foreach (var tr in asm.MainModule.GetTypeReferences()) {
          var name = tr.FullName;
          if (name.Contains("Microsoft.Xna.Framework.Avatar", StringComparison.Ordinal)) Add("Avatar type", name, "Type", "Avatar compatibility required");
          else if (name.Contains("Microsoft.Xna.Framework.GamerServices", StringComparison.Ordinal)) Add("GamerServices type", name, "Type", "NetStub compatibility required");
          else if (name.Contains("Microsoft.Xna.Framework.Net.", StringComparison.Ordinal)) Add("Networking type", name, "Type", "NetStub compatibility required");
          if (name.Contains("ModelMeshCollection/Enumerator", StringComparison.Ordinal) || name.Contains("ModelMeshPartCollection/Enumerator", StringComparison.Ordinal)) Add("ModelMesh enumerator", name, "Type", "Verify nested enumerator implementation");
        }
        foreach (var member in asm.MainModule.GetMemberReferences()) {
          if (member is not MethodReference method) continue;
          var owner = method.DeclaringType;
          if (owner is ArrayType array && array.Rank > 1 && array.ElementType.FullName.StartsWith("Microsoft.Xna.Framework", StringComparison.Ordinal))
            Add("XNA multidimensional array", method.FullName, "Method", "CLR array operation; verify array shape, not element methods");
          if ((owner.FullName.Contains("ModelMeshCollection/Enumerator", StringComparison.Ordinal) || owner.FullName.Contains("ModelMeshPartCollection/Enumerator", StringComparison.Ordinal)) && (method.Name is "get_Current" or "MoveNext" or "Dispose" or ".ctor"))
            Add("ModelMesh enumerator method", method.FullName, "Method", "Potential FNA enumerator mismatch");
        }
        void Add(string category, string api, string kind, string note) {
          var key = game + "\0" + relative + "\0" + category + "\0" + api;
          if (dedup.Add(key)) rows.Add(new(game, relative, assembly, category, kind, api, signed, note));
        }
      } catch (Exception ex) { errors.Add($"{game}\t{relative}\t{ex.GetType().Name}: {ex.Message}"); }
    }
  } catch (Exception ex) { errors.Add($"{game}\t<enumeration>\t{ex.Message}"); }
  Console.WriteLine($"{game}: {scanned} assemblies scanned; {rows.Count(r => r.Game == game)} findings");
}
static string Csv(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
var csv = new StringBuilder("Game,File,Assembly,Category,Kind,API,StrongNamed,Note\r\n");
foreach (var r in rows.OrderBy(r => r.Game).ThenBy(r => r.File).ThenBy(r => r.Category))
 csv.AppendLine(string.Join(",", new[]{r.Game,r.File,r.Assembly,r.Category,r.Kind,r.Api,r.StrongNamed.ToString(),r.Note}.Select(Csv)));
File.WriteAllText(Path.Combine(output,"api-findings.csv"),csv.ToString(),new UTF8Encoding(true));
var summary = rows.GroupBy(r => r.Game).Select(g => new { Game=g.Key, Findings=g.Count(), Categories=string.Join("; ",g.Select(r=>r.Category).Distinct().Order()), Assemblies=g.Select(r=>r.File).Distinct().Count() }).OrderByDescending(x=>x.Findings).ToArray();
var sum = new StringBuilder("Game,Findings,AffectedAssemblies,Categories\r\n");
foreach(var s in summary) sum.AppendLine(string.Join(",",new[]{s.Game,s.Findings.ToString(),s.Assemblies.ToString(),s.Categories}.Select(Csv)));
File.WriteAllText(Path.Combine(output,"game-summary.csv"),sum.ToString(),new UTF8Encoding(true));
File.WriteAllLines(Path.Combine(output,"scan-errors.txt"),errors);
File.WriteAllText(Path.Combine(output,"report.json"),JsonSerializer.Serialize(new { Root=root, GamesScanned=dirs.Length, GamesWithFindings=summary.Length, Findings=rows.Count, ReadErrors=errors.Count },new JsonSerializerOptions {WriteIndented=true}));
Console.WriteLine($"Done. {dirs.Length} game folders, {summary.Length} games with findings, {rows.Count} findings, {errors.Count} read errors. Reports: {output}");
return 0;
record Row(string Game,string File,string Assembly,string Category,string Kind,string Api,bool StrongNamed,string Note);

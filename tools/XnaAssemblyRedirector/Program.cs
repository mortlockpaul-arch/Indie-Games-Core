using Mono.Cecil;
using System.Collections.Generic;

internal static class Program
{
    private static readonly HashSet<string> FnaNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.Xna.Framework", "Microsoft.Xna.Framework.Game", "Microsoft.Xna.Framework.Graphics",
        "Microsoft.Xna.Framework.Audio", "Microsoft.Xna.Framework.Content", "Microsoft.Xna.Framework.Input",
        "Microsoft.Xna.Framework.Xact"
    };
    private static readonly HashSet<string> StubNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.Xna.Framework.GamerServices", "Microsoft.Xna.Framework.Net",
        "Microsoft.Xna.Framework.Storage", "Microsoft.Xna.Framework.Avatar"
    };

    private static int Main(string[] args)
    {
        try
        {
            var opts = Parse(args);
            var mode = opts.GetValueOrDefault("mode", "scan").ToLowerInvariant();
            if (mode == "apply") mode = "patch";
            if (mode is not ("scan" or "patch" or "verify" or "verify-members" or "sanitize" or "repair-identities")) throw new ArgumentException("--mode must be scan, patch, verify, verify-members, sanitize, or repair-identities");
            if (mode == "repair-identities") return RepairIdentities(opts);
            if (!opts.TryGetValue("input", out var input)) throw new ArgumentException("Missing --input <dll-or-folder>");
            var files = Directory.Exists(input)
                ? Directory.EnumerateFiles(input, "*.dll", SearchOption.TopDirectoryOnly).ToArray()
                : new[] { Path.GetFullPath(input) };
            if (files.Length == 0) { Console.WriteLine("No DLLs found"); return 0; }
            string? fnaPath = opts.GetValueOrDefault("fna");
            string? stubPath = opts.GetValueOrDefault("netstub") ?? opts.GetValueOrDefault("stub");
            string? output = opts.GetValueOrDefault("output");
            if (mode == "sanitize" && string.IsNullOrWhiteSpace(output))
                throw new ArgumentException("Sanitize requires --output <folder>");
            if (mode == "patch" && (string.IsNullOrWhiteSpace(fnaPath) || string.IsNullOrWhiteSpace(output)))
                throw new ArgumentException("Patch requires --fna <FNA.dll> and --output <folder>");

            if (mode == "patch" && !Directory.Exists(input) && !File.Exists(input))
                throw new FileNotFoundException("Input not found", input);
            var fnaTypes = LoadTypes(fnaPath);
            var stubTypes = LoadTypes(stubPath);
            var fnaDefinitions = LoadDefinitions(fnaPath);
            var stubDefinitions = LoadDefinitions(stubPath);
            var replacement = LoadTypes(opts.GetValueOrDefault("replacement"));
            int failures = 0, patched = 0;
            foreach (var file in files)
            {
                try
                {
                    // Cecil also resolves referenced assemblies while WRITING metadata
                    // (for example, when serializing constants whose types live in NetStub).
                    // The resolver must be attached to the input module, not just used
                    // while loading replacement type definitions.
                    using var resolver = new DefaultAssemblyResolver();
                    foreach (var candidate in new[] { file, fnaPath, stubPath, opts.GetValueOrDefault("replacement") })
                    {
                        if (string.IsNullOrWhiteSpace(candidate)) continue;
                        var directory = Path.GetDirectoryName(Path.GetFullPath(candidate));
                        if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                            resolver.AddSearchDirectory(directory);
                    }
                    using var assembly = AssemblyDefinition.ReadAssembly(file, new ReaderParameters
                    {
                        InMemory = true,
                        AssemblyResolver = resolver
                    });
                    var module = assembly.MainModule;
                    if (mode == "sanitize")
                    {
                        SanitizeAssembly(assembly, file, output!, opts.ContainsKey("strip-strong-name"));
                        patched++;
                        continue;
                    }
                    var xna = module.AssemblyReferences.Where(r => r.Name.StartsWith("Microsoft.Xna.Framework", StringComparison.OrdinalIgnoreCase)).ToArray();
                    Console.WriteLine($"[{Path.GetFileName(file)}] XNA references: {xna.Length}");
                    foreach (var r in xna) Console.WriteLine($"  {r.FullName}");
                    var dependentReferences = replacement == null ? Array.Empty<AssemblyNameReference>() :
                        module.AssemblyReferences.Where(r => r.Name.Equals(replacement.Value.assembly.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (mode == "scan" || (xna.Length == 0 && dependentReferences.Length == 0 && mode != "verify-members")) continue;
                    foreach (var reference in dependentReferences)
                    {
                        Console.WriteLine($"  Replacement dependency: {reference.FullName} -> {replacement!.Value.assembly.FullName}");
                        if (mode != "patch") continue;
                        reference.Version = replacement!.Value.assembly.Version;
                        reference.Culture = replacement.Value.assembly.Culture;
                        reference.PublicKey = Array.Empty<byte>();
                        reference.PublicKeyToken = replacement.Value.assembly.PublicKeyToken;
                        reference.HasPublicKey = false;
                    }
                    var unsupported = new SortedSet<string>(StringComparer.Ordinal);

                    var replacementAssemblies =
                        new List<(AssemblyNameReference assembly, HashSet<string> types)>();

                    if (fnaTypes != null)
                        replacementAssemblies.Add(fnaTypes.Value);

                    if (stubTypes != null)
                        replacementAssemblies.Add(stubTypes.Value);

                    // Maps each original XNA type reference to its replacement assembly.
                    var typeMappings =
                        new Dictionary<TypeReference, AssemblyNameReference>();

                    var missingTypes = new HashSet<string>(StringComparer.Ordinal);
                    var typeRefs = module.GetTypeReferences().ToArray();

                    foreach (var tr in typeRefs)
                    {
                        var top = tr;

                        while (top.DeclaringType != null)
                            top = top.DeclaringType;

                        if (top.Scope is not AssemblyNameReference original ||
                            !original.Name.StartsWith(
                                "Microsoft.Xna.Framework",
                                StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        // Discover which replacement assembly actually defines the type.
                        var matches = replacementAssemblies
                            .Where(candidate => candidate.types.Contains(GetReplacementTypeName(top)))
                            .ToArray();

                        if (matches.Length == 0)
                        {
                            missingTypes.Add(top.FullName);
                            unsupported.Add(
                                $"Missing replacement for {top.FullName} " +
                                $"(original: {original.Name})");

                            continue;
                        }

                        if (matches.Length > 1)
                        {
                            unsupported.Add(
                                $"Ambiguous replacement for {top.FullName}: " +
                                string.Join(", ", matches.Select(m => m.assembly.Name)));

                            continue;
                        }

                        typeMappings[top] = matches[0].assembly;
                    }

                    if (unsupported.Count > 0)
                    {
                        foreach (var item in unsupported.Take(30))
                            Console.WriteLine($"  UNSUPPORTED: {item}");

                        if (missingTypes.Count > 0)
                            LogUnmappedCallSites(module, missingTypes);

                        Console.WriteLine(
                            $"  SKIPPED: {unsupported.Count} incompatible or unmapped type(s)");

                        failures++;
                        continue;
                    }

                    var legacyColorConstructors = new List<MethodReference>();
                    if (mode == "verify-members" || mode == "patch")
                    {
                        var memberProblems = VerifyMembers(module, typeMappings, fnaDefinitions, stubDefinitions, legacyColorConstructors);
                        if (memberProblems.Count > 0)
                        {
                            foreach (var problem in memberProblems)
                                Console.WriteLine($"  INCOMPATIBLE: {problem}");
                            Console.WriteLine($"  FAILED: {memberProblems.Count} incompatible member reference(s)");
                            failures++;
                            continue;
                        }
                        Console.WriteLine("  Member verification passed (methods, constructors and fields)");
                        if (mode == "verify-members") continue;
                    }

                    if (mode == "verify")
                    {
                        Console.WriteLine(
                            $"  Type-level verification passed " +
                            $"({typeMappings.Count} type references mapped; members NOT verified)");

                        continue;
                    }
                    // Strong-name removal is explicitly opt-in and only affects the output copy.
                    bool stripStrongName = opts.ContainsKey("strip-strong-name");
                    bool isStrongNamed = assembly.Name.HasPublicKey ||
                        (module.Attributes & ModuleAttributes.StrongNameSigned) != 0;

                    if (isStrongNamed && !stripStrongName)
                    {
                        Console.WriteLine("  SKIPPED: strong-named assembly; use --strip-strong-name to patch a test copy");
                        failures++;
                        continue;
                    }

                    if (isStrongNamed)
                    {
                        Console.WriteLine("  Removing strong-name identity from output assembly");
                        assembly.Name.PublicKey = Array.Empty<byte>();
                        assembly.Name.HasPublicKey = false;
                        module.Attributes &= ~ModuleAttributes.StrongNameSigned;
                    }
                    foreach (var constructor in legacyColorConstructors)
                    {
                        // Byte arguments already occupy int32 slots on the IL evaluation stack.
                        foreach (var parameter in constructor.Parameters)
                            parameter.ParameterType = module.TypeSystem.Int32;
                    }
                    if (legacyColorConstructors.Count > 0)
                        Console.WriteLine($"  Rebound {legacyColorConstructors.Count} XNA 3.0/3.1 Color constructor reference(s) to FNA Color(int, int, int, int)");

                    // Rewrite each mapped XNA type reference to its actual replacement assembly.
                    foreach (var (type, targetAssembly) in typeMappings)
                    {
                        var targetReference = module.AssemblyReferences
                            .FirstOrDefault(r => r.FullName == targetAssembly.FullName);

                        if (targetReference == null)
                        {
                            targetReference = new AssemblyNameReference(
                                targetAssembly.Name,
                                targetAssembly.Version)
                            {
                                Culture = targetAssembly.Culture,
                                PublicKeyToken = targetAssembly.PublicKeyToken
                            };

                            module.AssemblyReferences.Add(targetReference);
                        }

                        if (IsLegacyXna3Color(type))
                            type.Namespace = "Microsoft.Xna.Framework";
                        type.Scope = targetReference;
                    }

                    // Remove only XNA references no longer used by any TypeReference or ExportedType.
                    // These checks are deliberately conservative; never delete a live reference.
                    int removed = 0;
                    foreach (var oldReference in xna)
                    {
                        bool usedByTypes = module.GetTypeReferences().Any(t =>
                            IsScopedTo(t, oldReference));
                        bool usedByExports = module.ExportedTypes.Any(t =>
                            IsExportScopedTo(t, oldReference));
                        if (!usedByTypes && !usedByExports)
                        {
                            module.AssemblyReferences.Remove(oldReference);
                            removed++;
                        }
                    }
                    var remaining = module.AssemblyReferences.Count(r =>
                        r.Name.StartsWith("Microsoft.Xna.Framework", StringComparison.OrdinalIgnoreCase));
                    Console.WriteLine($"  Redirected types: {typeMappings.Count}; removed XNA references: {removed}; remaining: {remaining}");
                    if (remaining != 0)
                    {
                        Console.WriteLine("  SKIPPED: original XNA references remain; refusing to write partial patch");
                        failures++;
                        continue;
                    }
                    Directory.CreateDirectory(output!);
                    var destination = Path.Combine(output!, Path.GetFileName(file));
                    if (Path.GetFullPath(destination).Equals(Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Output must differ from original folder");
                    assembly.Write(destination);
                    using (var check = AssemblyDefinition.ReadAssembly(destination))
                    {
                        var leftover = check.MainModule.AssemblyReferences.Where(r =>
                            r.Name.StartsWith("Microsoft.Xna.Framework", StringComparison.OrdinalIgnoreCase)).ToArray();
                        if (leftover.Length != 0)
                        {
                            File.Delete(destination);
                            throw new InvalidOperationException($"Post-write validation failed: {leftover.Length} XNA references remain");
                        }
                        if (isStrongNamed && (check.Name.HasPublicKey ||
                            (check.MainModule.Attributes & ModuleAttributes.StrongNameSigned) != 0))
                        {
                            File.Delete(destination);
                            throw new InvalidOperationException("Post-write validation failed: strong-name metadata remains");
                        }
                    }
                    patched++;
                    Console.WriteLine($"  PATCHED: {destination} (type and member metadata checked)");
                }
                catch (Exception ex) { failures++; Console.Error.WriteLine($"ERROR {file}: {ex}"); }
            }
            Console.WriteLine($"Finished: {files.Length} scanned, {patched} patched, {failures} skipped/failed");
            return failures > 0 ? 2 : 0;
        }
        catch (Exception ex) { Console.Error.WriteLine($"ERROR {ex}"); return 1; }
    }

    // Repair signed assembly references in a complete staged managed assembly set.
    // Input and --patched are never modified. All writes are to --output.
    private static int RepairIdentities(Dictionary<string, string> opts)
    {
        if (!opts.TryGetValue("input", out var input) || !Directory.Exists(input))
            throw new ArgumentException("Repair requires --input <staging-folder>");
        if (!opts.TryGetValue("output", out var output) || string.IsNullOrWhiteSpace(output))
            throw new ArgumentException("Repair requires --output <new-folder>");
        string? patched = opts.GetValueOrDefault("patched");
        if (patched != null && !Directory.Exists(patched))
            throw new DirectoryNotFoundException(patched);
        bool dryRun = opts.ContainsKey("dry-run") || opts.ContainsKey("whatif");
        bool allowStrip = opts.ContainsKey("strip-strong-name");
        bool normalizeArchitecture = opts.ContainsKey("normalize-architecture");
        string inFull = Path.GetFullPath(input).TrimEnd(Path.DirectorySeparatorChar);
        string outFull = Path.GetFullPath(output).TrimEnd(Path.DirectorySeparatorChar);
        if (outFull.Equals(inFull, StringComparison.OrdinalIgnoreCase) ||
            outFull.StartsWith(inFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Output must be outside input folder");
        if (patched != null)
        {
            string patchFull = Path.GetFullPath(patched).TrimEnd(Path.DirectorySeparatorChar);
            if (outFull.Equals(patchFull, StringComparison.OrdinalIgnoreCase) ||
                outFull.StartsWith(patchFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Output must be outside patched folder");
        }
        if (Directory.Exists(outFull) && Directory.EnumerateFileSystemEntries(outFull).Any())
            throw new InvalidOperationException("Output folder must be empty to avoid stale assemblies: " + outFull);

        var staged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(inFull, "*", SearchOption.AllDirectories))
        {
            if (!IsManagedCandidate(path)) continue;
            staged[Path.GetRelativePath(inFull, path)] = path;
        }
        if (patched != null)
            foreach (var path in Directory.EnumerateFiles(patched, "*", SearchOption.AllDirectories))
            {
                if (!IsManagedCandidate(path)) continue;
                staged[Path.GetRelativePath(patched, path)] = path;
            }
        if (staged.Count == 0) throw new InvalidOperationException("No DLL or EXE files found");

        var identities = new Dictionary<string, AssemblyNameDefinition>(StringComparer.OrdinalIgnoreCase);
        var loaded = new Dictionary<string, AssemblyDefinition>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var (relative, path) in staged)
            {
                try
                {
                    var asm = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { InMemory = true });
                    if (identities.ContainsKey(asm.Name.Name))
                    {
                        asm.Dispose();
                        throw new InvalidOperationException("Duplicate assembly name in staging: " + relative +
                            " (duplicate identity)");
                    }
                    // Establish the final identity before repairing dependent references.
                    // Normalizing a signed assembly changes its identity when the signature is stripped.
                    if (normalizeArchitecture &&
                        (asm.MainModule.Attributes & ModuleAttributes.Required32Bit) != 0 &&
                        asm.MainModule.Architecture == TargetArchitecture.I386 &&
                        (asm.MainModule.Attributes & ModuleAttributes.ILOnly) != 0 &&
                        (asm.Name.HasPublicKey ||
                         (asm.MainModule.Attributes & ModuleAttributes.StrongNameSigned) != 0))
                    {
                        if (!allowStrip)
                            throw new InvalidOperationException($"Architecture normalization requires stripping signature for {relative}; use --strip-strong-name");
                        asm.Name.PublicKey = Array.Empty<byte>();
                        asm.Name.HasPublicKey = false;
                        asm.MainModule.Attributes &= ~ModuleAttributes.StrongNameSigned;
                    }
                    loaded[relative] = asm;
                    identities.Add(asm.Name.Name, asm.Name);
                }
                catch (BadImageFormatException)
                {
                    Console.WriteLine("SKIP native/unmanaged: " + relative);
                }
            }
            if (loaded.Count == 0) throw new InvalidOperationException("No managed assemblies found");
            var modified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int iteration = 0;
            while (true)
            {
                if (++iteration > loaded.Count + 1)
                    throw new InvalidOperationException("Identity repair did not converge");
                bool changed = false;
                foreach (var (relative, asm) in loaded)
                {
                    foreach (var reference in asm.MainModule.AssemblyReferences)
                    {
                        if (!identities.TryGetValue(reference.Name, out var target)) continue;
                        if (SameIdentity(reference, target)) continue;
                        if (reference.Version != target.Version)
                            throw new InvalidOperationException($"Version mismatch: {relative}: {reference.FullName} vs {target.FullName}");
                        bool signed = asm.Name.HasPublicKey ||
                            (asm.MainModule.Attributes & ModuleAttributes.StrongNameSigned) != 0;
                        if (signed && !allowStrip)
                            throw new InvalidOperationException($"Signed dependent {relative} must be rewritten; use --strip-strong-name for staged copies");
                        Console.WriteLine($"REPAIR {relative}: {reference.FullName} -> {target.FullName}");
                        reference.Version = target.Version;
                        reference.Culture = target.Culture;
                        reference.PublicKey = Array.Empty<byte>();
                        reference.PublicKeyToken = target.PublicKeyToken;
                        reference.HasPublicKey = false;
                        modified.Add(relative);
                        changed = true;
                        if (signed)
                        {
                            Console.WriteLine("STRIP dependent identity: " + relative);
                            asm.Name.PublicKey = Array.Empty<byte>();
                            asm.Name.HasPublicKey = false;
                            asm.MainModule.Attributes &= ~ModuleAttributes.StrongNameSigned;
                        }
                    }
                }
                if (!changed) break;
            }
            // Hide legacy SunBurn attributes from game projects.
            foreach (var (relative, asm) in loaded)
            {
                if (asm.Name.Name is not ("SynapseGaming-SunBurn-Pro" or "SynapseGaming-SunBurn-Indie") ||
                    asm.Name.Version != new Version(2, 0, 18, 7))
                    continue;

                foreach (var type in asm.MainModule.Types)
                {
                    if (!type.IsPublic || type.BaseType?.FullName != "System.Attribute" ||
                        (type.FullName != "System.STAThreadAttribute" &&
                         type.FullName != "System.SerializableAttribute"))
                        continue;

                    bool hasExternalReference = loaded.Values.Any(other =>
                        other != asm && other.MainModule.GetTypeReferences().Any(reference =>
                            reference.FullName == type.FullName &&
                            reference.Scope is AssemblyNameReference scope &&
                            scope.Name == asm.Name.Name));

                    if (hasExternalReference)
                    {
                        Console.WriteLine($"KEEP PUBLIC {relative}: {type.FullName} is used by another staged assembly");
                        continue;
                    }

                    if (asm.Name.HasPublicKey ||
                        (asm.MainModule.Attributes & ModuleAttributes.StrongNameSigned) != 0)
                        throw new InvalidOperationException($"SunBurn attribute repair requires an unsigned staged copy: {relative}");

                    type.IsPublic = false;
                    modified.Add(relative);
                    Console.WriteLine($"INTERNALIZE {relative}: {type.FullName}");
                }
            }
            // Normalize only IL-only I386 assemblies which explicitly require a 32-bit process.
            // This does not make native or mixed-mode x86 code compatible with x64.
            int architectureNormalized = 0;
            if (normalizeArchitecture)
            {
                foreach (var (relative, asm) in loaded)
                {
                    var module = asm.MainModule;
                    bool requires32Bit = (module.Attributes & ModuleAttributes.Required32Bit) != 0;
                    if (!requires32Bit) continue;
                    if (module.Architecture != TargetArchitecture.I386 ||
                        (module.Attributes & ModuleAttributes.ILOnly) == 0)
                        throw new InvalidOperationException($"Cannot safely normalize non-IL-only/I386 assembly: {relative}");
                    bool signed = asm.Name.HasPublicKey ||
                        (module.Attributes & ModuleAttributes.StrongNameSigned) != 0;
                    if (signed && !allowStrip)
                        throw new InvalidOperationException($"Architecture normalization requires stripping signature for {relative}; use --strip-strong-name");
                    if (signed)
                    {
                        asm.Name.PublicKey = Array.Empty<byte>();
                        asm.Name.HasPublicKey = false;
                        module.Attributes &= ~ModuleAttributes.StrongNameSigned;
                    }
                    module.Attributes &= ~ModuleAttributes.Required32Bit;
                    modified.Add(relative);
                    architectureNormalized++;
                    Console.WriteLine($"NORMALIZE x64-compatible IL: {relative} (32BITREQ cleared)");
                }
            }
            int unresolved = 0;
            foreach (var (relative, asm) in loaded)
                foreach (var reference in asm.MainModule.AssemblyReferences)
                    if (identities.TryGetValue(reference.Name, out var target) && !SameIdentity(reference, target))
                    {
                        Console.Error.WriteLine($"UNRESOLVED {relative}: {reference.FullName} != {target.FullName}");
                        unresolved++;
                    }
            if (unresolved > 0) return 2;
            Console.WriteLine($"Identity check passed: {loaded.Count} managed assemblies; {modified.Count} changed; architecture normalized={architectureNormalized}; dry-run={dryRun}");
            if (dryRun) return 0;
            Directory.CreateDirectory(outFull);
            foreach (var (relative, path) in staged)
            {
                string dest = Path.Combine(outFull, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (modified.Contains(relative)) loaded[relative].Write(dest);
                else File.Copy(path, dest, overwrite: false);
            }
            // Reopen all written managed files, ensuring the serialized metadata is consistent.
            var actual = new Dictionary<string, AssemblyNameDefinition>(StringComparer.OrdinalIgnoreCase);
            foreach (var relative in loaded.Keys)
            {
                using var asm = AssemblyDefinition.ReadAssembly(Path.Combine(outFull, relative));
                actual.Add(asm.Name.Name, asm.Name);
                if (normalizeArchitecture &&
                    (asm.MainModule.Attributes & ModuleAttributes.Required32Bit) != 0 &&
                    asm.MainModule.Architecture == TargetArchitecture.I386 &&
                    (asm.MainModule.Attributes & ModuleAttributes.ILOnly) != 0)
                    throw new InvalidOperationException($"Post-write architecture normalization failed: {relative}");
            }
            foreach (var relative in loaded.Keys)
            {
                using var asm = AssemblyDefinition.ReadAssembly(Path.Combine(outFull, relative));
                foreach (var reference in asm.MainModule.AssemblyReferences)
                    if (actual.TryGetValue(reference.Name, out var target) && !SameIdentity(reference, target))
                        throw new InvalidOperationException($"Post-write identity mismatch: {relative}: {reference.FullName} vs {target.FullName}");
            }
            Console.WriteLine("PASS: output identity graph validated at " + outFull);
            return 0;
        }
        finally { foreach (var asm in loaded.Values) asm.Dispose(); }
    }

    private static bool IsManagedCandidate(string path) =>
        Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase);

    private static bool SameIdentity(AssemblyNameReference a, AssemblyNameReference b) =>
        a.Version == b.Version &&
        string.Equals(a.Culture ?? "", b.Culture ?? "", StringComparison.OrdinalIgnoreCase) &&
        a.PublicKeyToken.SequenceEqual(b.PublicKeyToken);

    // Recovery-only mode: rename invalid metadata identifiers before ILSpy decompilation.
    // This is not a general-purpose deobfuscator; it must not replace production binaries.
    private static void SanitizeAssembly(AssemblyDefinition assembly, string source, string output,
        bool stripStrongName)
    {
        var module = assembly.MainModule;
        bool signed = assembly.Name.HasPublicKey ||
            (module.Attributes & ModuleAttributes.StrongNameSigned) != 0;
        if (signed && !stripStrongName)
            throw new InvalidOperationException("Strong-named input: add --strip-strong-name for a recovery copy");

        static bool Bad(char ch) => char.IsControl(ch) || char.IsSurrogate(ch) ||
            char.IsWhiteSpace(ch) || ch == '\u200b' || ch == '\u200c' || ch == '\u200d';
        static string Clean(string value)
        {
            if (string.IsNullOrEmpty(value)) return "_unnamed";
            var sb = new System.Text.StringBuilder();
            foreach (char ch in value)
                if (Bad(ch)) sb.Append("_u").Append(((int)ch).ToString("X4")).Append('_');
                else sb.Append(ch);
            if (char.IsDigit(sb[0])) sb.Insert(0, "_id_");
            return sb.ToString();
        }
        static IEnumerable<TypeDefinition> Types(TypeDefinition type)
        {
            yield return type;
            foreach (var nested in type.NestedTypes)
                foreach (var t in Types(nested)) yield return t;
        }
        static string Unique(string desired, HashSet<string> used)
        {
            if (used.Add(desired)) return desired;
            for (int n = 1; ; n++)
            {
                var candidate = desired + "_recovered_" + n;
                if (used.Add(candidate)) return candidate;
            }
        }
        var types = module.Types.SelectMany(Types).ToArray();
        var rename = new Dictionary<MemberReference, string>();
        var typeNames = new Dictionary<TypeDefinition, (string name, string ns)>();

        // Reserve names per declaring namespace / enclosing type, so newly cleaned
        // names cannot collide with existing types. Rename nested types that would
        // have the same C# identifier as their enclosing type.
        var usedTypeNames = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            string ns = string.IsNullOrEmpty(type.Namespace) ? "" : Clean(type.Namespace);
            string scope = type.DeclaringType == null ? "namespace:" + ns :
                "parent:" + type.DeclaringType.MetadataToken.ToInt32();
            if (!usedTypeNames.TryGetValue(scope, out var used))
                usedTypeNames[scope] = used = new HashSet<string>(StringComparer.Ordinal);
            string name = Clean(type.Name);
            if (type.DeclaringType != null &&
                name == typeNames[type.DeclaringType].name)
                name += "_nested";
            name = Unique(name, used);
            typeNames[type] = (name, ns);
        }
        foreach (var type in types)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            // A field/property/event cannot share an identifier with another
            // field/property/event, or with a method group in C#.
            foreach (var nested in type.NestedTypes) used.Add(typeNames[nested].name);
            foreach (var field in type.Fields)
                rename[field] = Unique(Clean(field.Name), used);
            foreach (var prop in type.Properties)
                rename[prop] = Unique(Clean(prop.Name), used);
            foreach (var ev in type.Events)
                rename[ev] = Unique(Clean(ev.Name), used);
            // Keep overloaded methods in the same name group; do not rename
            // constructors or CLR special-name methods.
            var methodNames = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var method in type.Methods)
            {
                if (method.IsConstructor || method.Name is ".ctor" or ".cctor")
                {
                    rename[method] = method.Name;
                    continue;
                }
                string cleaned = Clean(method.Name);
                if (!methodNames.TryGetValue(method.Name, out var mapped))
                {
                    if (cleaned == typeNames[type].name) cleaned += "_method";
                    mapped = Unique(cleaned, used);
                    methodNames[method.Name] = mapped;
                }
                rename[method] = mapped;
            }
        }
        // Capture reference-to-definition mappings BEFORE renaming the definitions.
        // Cecil references and definitions can be different objects.
        var typeRefs = module.GetTypeReferences().ToArray();
        var memberRefs = module.GetMemberReferences().ToArray();
        var typeFixes = new List<(TypeReference reference, string name, string ns)>();
        var memberFixes = new List<(MemberReference reference, string name)>();
        foreach (var tr in typeRefs)
        {
            try
            {
                var def = tr.Resolve();
                if (def != null && typeNames.TryGetValue(def, out var newName))
                    typeFixes.Add((tr, newName.name, newName.ns));
            }
            catch (AssemblyResolutionException) { }
        }
        // IL operands are not guaranteed to be returned by GetMemberReferences().
        // In particular, MemberRef/MethodSpec operands can retain the original
        // control-character names after their MethodDef/FieldDef is renamed.
        // Capture *every* operand before changing definitions, then update it.
        var allReferences = new HashSet<MemberReference>(ReferenceEqualityComparer.Instance);
        foreach (var mr in memberRefs) allReferences.Add(mr);
        foreach (var type in types)
            foreach (var method in type.Methods)
                if (method.HasBody)
                    foreach (var instruction in method.Body.Instructions)
                        if (instruction.Operand is MemberReference mr)
                            allReferences.Add(mr);

        // Fallback to exact original name and signature within the original
        // declaring type when Cecil's Resolve() cannot resolve a self-reference.
        MemberReference? FindDefinition(MemberReference mr)
        {
            try
            {
                var resolved = mr switch
                {
                    MethodReference m => (MemberReference?)m.Resolve(),
                    FieldReference f => f.Resolve(),
                    _ => null
                };
                if (resolved != null && rename.ContainsKey(resolved)) return resolved;
            }
            catch (AssemblyResolutionException) { }
            catch (InvalidOperationException) { }

            // Some obfuscated metadata contains MemberReferences without a
            // DeclaringType. These cannot be safely matched by signature.
            if (mr.DeclaringType == null) return null;
            TypeDefinition? declaring;
            try { declaring = mr.DeclaringType.Resolve(); }
            catch (AssemblyResolutionException) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (NullReferenceException) { return null; }
            if (declaring == null || !typeNames.ContainsKey(declaring)) return null;
            if (mr is FieldReference fr)
                return declaring.Fields.FirstOrDefault(f => f.Name == fr.Name &&
                    f.FieldType.FullName == fr.FieldType.FullName);
            if (mr is MethodReference methodRef)
            {
                // Name, generic arity, and full parameter/return types are
                // needed to disambiguate overloaded obfuscated methods.
                return declaring.Methods.FirstOrDefault(m =>
                    m.Name == methodRef.Name &&
                    m.GenericParameters.Count == methodRef.GenericParameters.Count &&
                    m.Parameters.Count == methodRef.Parameters.Count &&
                    m.ReturnType.FullName == methodRef.ReturnType.FullName &&
                    m.Parameters.Select(x => x.ParameterType.FullName)
                        .SequenceEqual(methodRef.Parameters.Select(x => x.ParameterType.FullName)));
            }
            return null;
        }
        foreach (var mr in allReferences)
        {
            var def = FindDefinition(mr);
            if (def != null && rename.TryGetValue(def, out var newName))
                memberFixes.Add((mr, newName));
        }
        int changed = 0;
        foreach (var type in types)
        {
            var (name, ns) = typeNames[type];
            if (type.Name != name) { type.Name = name; changed++; }
            if (type.Namespace != ns) { type.Namespace = ns; changed++; }
            foreach (var method in type.Methods)
            {
                // Parameter names must be unique within each method. Obfuscated
                // empty names previously all became "_unnamed" (CS0100).
                var usedParameterNames = new HashSet<string>(StringComparer.Ordinal);
                for (int parameterIndex = 0; parameterIndex < method.Parameters.Count; parameterIndex++)
                {
                    var param = method.Parameters[parameterIndex];
                    var cleaned = Clean(param.Name);
                    if (cleaned == "_unnamed") cleaned = "param_" + parameterIndex;
                    var uniqueName = Unique(cleaned, usedParameterNames);
                    if (param.Name != uniqueName) { param.Name = uniqueName; changed++; }
                }
                foreach (var gp in method.GenericParameters)
                {
                    var cleaned = Clean(gp.Name);
                    if (gp.Name != cleaned) { gp.Name = cleaned; changed++; }
                }
            }
            foreach (var gp in type.GenericParameters)
            {
                var cleaned = Clean(gp.Name);
                if (gp.Name != cleaned) { gp.Name = cleaned; changed++; }
            }
        }
        foreach (var (def, name) in rename)
            if (def.Name != name) { def.Name = name; changed++; }
        foreach (var (reference, name, ns) in typeFixes)
        {
            reference.Name = name;
            reference.Namespace = ns;
        }
        foreach (var (reference, name) in memberFixes)
        {
            // Mono.Cecil does not permit renaming MethodSpecification.
            if (reference is Mono.Cecil.MethodSpecification)
                continue;

            if (reference.Name != name)
                reference.Name = name;
        }
        if (signed)
        {
            assembly.Name.PublicKey = Array.Empty<byte>();
            assembly.Name.HasPublicKey = false;
            module.Attributes &= ~ModuleAttributes.StrongNameSigned;
        }
        Directory.CreateDirectory(output);
        var destination = Path.Combine(output, Path.GetFileName(source));
        if (Path.GetFullPath(destination).Equals(Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Output must differ from original folder");
        assembly.Write(destination);
        Console.WriteLine($"  SANITIZED: {changed} identifiers; {typeFixes.Count} type references and {memberFixes.Count} member reference objects mapped");
        Console.WriteLine($"  Output: {destination}");
        Console.WriteLine("  Recovery only: cross-assembly references and all obfuscation patterns are NOT repaired");
    }

    private static bool IsScopedTo(TypeReference type, AssemblyNameReference reference)
    {
        while (type is TypeSpecification specification)
            type = specification.ElementType;
        while (type.DeclaringType != null)
            type = type.DeclaringType;
        return ReferenceEquals(type.Scope, reference);
    }

    private static bool IsExportScopedTo(ExportedType type, AssemblyNameReference reference)
    {
        return ReferenceEquals(type.Scope, reference);
    }

    private static Dictionary<string, TypeDefinition>? LoadDefinitions(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        using var assembly = AssemblyDefinition.ReadAssembly(path);
        var definitions = new Dictionary<string, TypeDefinition>(StringComparer.Ordinal);
        void Add(TypeDefinition type)
        {
            definitions[type.FullName] = type;
            foreach (var nested in type.NestedTypes) Add(nested);
        }
        foreach (var type in assembly.MainModule.Types) Add(type);
        return definitions;
    }

    private static List<string> VerifyMembers(
        ModuleDefinition module,
        Dictionary<TypeReference, AssemblyNameReference> mappings,
        Dictionary<string, TypeDefinition>? fna,
        Dictionary<string, TypeDefinition>? stub,
        List<MethodReference> legacyColorConstructors)
    {
        var issues = new SortedSet<string>(StringComparer.Ordinal);
        var mapped = mappings.ToDictionary(x => x.Key.FullName, x => x.Value.Name, StringComparer.Ordinal);
        foreach (var member in module.GetMemberReferences())
        {
            // Cecil represents CLR multidimensional array operations as member
            // references owned by ArrayType, not by the array element class.
            // Do not look for Get/Set/.ctor on e.g. RasterizerState itself.
            if (member.DeclaringType is ArrayType arrayType && arrayType.Rank > 1)
            {
                var element = Unwrap(arrayType.ElementType);
                if (mappings.Keys.Any(t => t.FullName == element.FullName))
                {
                    if (member is not MethodReference arrayMethod ||
                        !IsValidMultidimensionalArrayMethod(arrayType, arrayMethod))
                        issues.Add($"ARRAY MEMBER {member.FullName}: invalid multidimensional array signature");
                }
                continue;
            }

            // Preserve nested type identity for member lookup. The mapping table
            // contains the outermost XNA type, but members can be declared on a
            // nested type such as ModelMeshCollection/Enumerator.
            var declaring = UnwrapSpecifications(member.DeclaringType);
            var mappingOwner = declaring;
            while (mappingOwner.DeclaringType != null)
                mappingOwner = mappingOwner.DeclaringType;
            var originalScope = mappingOwner.Scope as AssemblyNameReference;
            string? target = mapped.GetValueOrDefault(mappingOwner.FullName);
            if (target == null && originalScope != null &&
                (originalScope.Name.Equals("FNA", StringComparison.OrdinalIgnoreCase) ||
                 originalScope.Name.Equals("FNA.NetStub", StringComparison.OrdinalIgnoreCase)))
                target = originalScope.Name;
            if (target == null) continue;

            var types = target.Equals("FNA", StringComparison.OrdinalIgnoreCase) ? fna : stub;
            if (types == null || !types.TryGetValue(GetReplacementTypeName(declaring), out var definition))
            {
                issues.Add($"{member.FullName}: target type not found in {target}");
                continue;
            }

            // GenericInstanceMethod represents a call-site instantiation. Compare its
            // generic method definition, not the instantiated argument list.
            if (member is MethodReference method)
            {
                var source = method is GenericInstanceMethod instance
                    ? instance.ElementMethod : method;
                bool found = GetHierarchy(definition, types).SelectMany(t => t.Methods).Any(candidate =>
                    candidate.Name == source.Name &&
                    candidate.HasThis == source.HasThis &&
                    candidate.GenericParameters.Count == source.GenericParameters.Count &&
                    candidate.Parameters.Count == source.Parameters.Count &&
                    SameType(candidate.ReturnType, source.ReturnType) &&
                    candidate.Parameters.Zip(source.Parameters,
                        (left, right) => SameType(left.ParameterType, right.ParameterType)).All(equal => equal));
                if (!found && target.Equals("FNA", StringComparison.OrdinalIgnoreCase) &&
                    IsLegacyXna3Color(declaring) && ReferenceEquals(source, method) &&
                    source.Name == ".ctor" && source.HasThis && !source.ExplicitThis &&
                    source.CallingConvention == MethodCallingConvention.Default &&
                    source.ReturnType.MetadataType == MetadataType.Void &&
                    source.Parameters.Count == 4 &&
                    source.Parameters.All(p => p.ParameterType.MetadataType == MetadataType.Byte) &&
                    definition.Methods.Any(candidate => candidate.IsConstructor && candidate.IsPublic &&
                        candidate.HasThis && candidate.CallingConvention == MethodCallingConvention.Default &&
                        candidate.Parameters.Count == 4 &&
                        candidate.Parameters.All(p => p.ParameterType.MetadataType == MetadataType.Int32)))
                {
                    legacyColorConstructors.Add(source);
                    continue;
                }
                if (!found)
                {
                    issues.Add($"METHOD {method.FullName} -> {target}");
                    var candidates = GetHierarchy(definition, types)
                        .SelectMany(t => t.Methods)
                        .Where(m => m.Name == source.Name).Take(5).ToArray();
                    if (candidates.Length == 0)
                        Console.WriteLine($"    No method named {source.Name} found in loaded {target} type hierarchy");
                    foreach (var candidate in candidates)
                    {
                        var reasons = new List<string>();
                        if (candidate.HasThis != source.HasThis) reasons.Add("static/instance mismatch");
                        if (candidate.GenericParameters.Count != source.GenericParameters.Count) reasons.Add("generic arity mismatch");
                        if (candidate.Parameters.Count != source.Parameters.Count) reasons.Add("parameter count mismatch");
                        if (!SameType(candidate.ReturnType, source.ReturnType)) reasons.Add("return type mismatch");
                        for (int i = 0; i < Math.Min(candidate.Parameters.Count, source.Parameters.Count); i++)
                            if (!SameType(candidate.Parameters[i].ParameterType, source.Parameters[i].ParameterType))
                                reasons.Add($"parameter {i + 1} mismatch: {candidate.Parameters[i].ParameterType.FullName} vs {source.Parameters[i].ParameterType.FullName}");
                        Console.WriteLine($"    Candidate: {candidate.FullName}");
                        Console.WriteLine($"    Reason: {(reasons.Count == 0 ? "signature matches; investigate metadata ownership" : string.Join("; ", reasons))}");
                    }
                }
            }
            else if (member is FieldReference field)
            {
                bool found = GetHierarchy(definition, types).SelectMany(t => t.Fields).Any(candidate =>
                    candidate.Name == field.Name && SameType(candidate.FieldType, field.FieldType));
                if (!found)
                {
                    issues.Add($"FIELD {field.FullName} -> {target}");
                    foreach (var candidate in GetHierarchy(definition, types).SelectMany(t => t.Fields)
                        .Where(f => f.Name == field.Name).Take(5))
                        Console.WriteLine($"    Field candidate: {candidate.FullName}; type match: {SameType(candidate.FieldType, field.FieldType)}");
                }
            }
        }
        return issues.ToList();
    }

    // CLR-supplied methods on a rectangular array. These are not declared by
    // the array element type, so comparing against FNA's element methods is wrong.
    private static bool IsValidMultidimensionalArrayMethod(ArrayType array, MethodReference method)
    {
        if (array.Rank < 2 || method.HasThis == false || method.GenericParameters.Count != 0)
            return false;
        var intType = array.Module.TypeSystem.Int32;
        bool Indices(int count) => method.Parameters.Count == count &&
            method.Parameters.All(p => SameType(p.ParameterType, intType));
        switch (method.Name)
        {
            case ".ctor":
                return SameType(method.ReturnType, array.Module.TypeSystem.Void) &&
                    (Indices(array.Rank) || Indices(array.Rank * 2));
            case "Get":
                return Indices(array.Rank) && SameType(method.ReturnType, array.ElementType);
            case "Set":
                return method.Parameters.Count == array.Rank + 1 &&
                    method.Parameters.Take(array.Rank).All(p => SameType(p.ParameterType, intType)) &&
                    SameType(method.Parameters[array.Rank].ParameterType, array.ElementType) &&
                    SameType(method.ReturnType, array.Module.TypeSystem.Void);
            case "Address":
                return Indices(array.Rank) && method.ReturnType is ByReferenceType byRef &&
                    SameType(byRef.ElementType, array.ElementType);
            default:
                return false;
        }
    }

    private static TypeReference UnwrapSpecifications(TypeReference type)
    {
        while (type is TypeSpecification specification)
            type = specification.ElementType;
        return type;
    }

    private static TypeReference Unwrap(TypeReference type)
    {
        while (type is TypeSpecification spec) type = spec.ElementType;
        while (type.DeclaringType != null) type = type.DeclaringType;
        return type;
    }

    private static IEnumerable<TypeDefinition> GetHierarchy(
        TypeDefinition definition, Dictionary<string, TypeDefinition> types)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (TypeDefinition? current = definition;
             current != null && visited.Add(current.FullName);)
        {
            yield return current;
            var baseType = current.BaseType;
            current = baseType != null && types.TryGetValue(Unwrap(baseType).FullName, out var parent)
                ? parent : null;
        }
    }

    // Compare structural signatures; Cecil generic parameter names/owners are not stable
    // across assemblies. Position and kind (method vs type) are the relevant identity.
    private static bool SameType(TypeReference left, TypeReference right)
    {
        if (left is GenericParameter lg && right is GenericParameter rg)
            return lg.Type == rg.Type && lg.Position == rg.Position;
        if (left is GenericInstanceType li && right is GenericInstanceType ri)
            return SameType(li.ElementType, ri.ElementType) &&
                   li.GenericArguments.Count == ri.GenericArguments.Count &&
                   li.GenericArguments.Zip(ri.GenericArguments, SameType).All(x => x);
        if (left is ArrayType la && right is ArrayType ra)
            return la.Rank == ra.Rank && SameType(la.ElementType, ra.ElementType);
        if (left is ByReferenceType lb && right is ByReferenceType rb)
            return SameType(lb.ElementType, rb.ElementType);
        if (left is PointerType lp && right is PointerType rp)
            return SameType(lp.ElementType, rp.ElementType);
        if (left is OptionalModifierType lom && right is OptionalModifierType rom)
            return SameType(lom.ModifierType, rom.ModifierType) && SameType(lom.ElementType, rom.ElementType);
        if (left is RequiredModifierType lrm && right is RequiredModifierType rrm)
            return SameType(lrm.ModifierType, rrm.ModifierType) && SameType(lrm.ElementType, rrm.ElementType);
        // TypeDefinition and TypeReference can describe the same CLR type.
        // Comparing their Cecil runtime classes produces false negatives.
        // All structural wrappers above have already been handled.
        if (left is TypeSpecification || right is TypeSpecification ||
            left is GenericParameter || right is GenericParameter)
            return false;
        return string.Equals(GetReplacementTypeName(left), GetReplacementTypeName(right), StringComparison.Ordinal);
    }

    private static void LogUnmappedCallSites(ModuleDefinition module, HashSet<string> missingTypes)
    {
        var sites = new HashSet<(string Caller, string Member)>();
        foreach (var type in module.GetTypes())
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody) continue;
                foreach (var instruction in method.Body.Instructions)
                {
                    if (instruction.Operand is MemberReference member &&
                        missingTypes.Any(name => member.FullName.Contains(name, StringComparison.Ordinal)))
                    {
                        sites.Add((method.FullName, member.FullName));
                    }
                }
            }
        }

        foreach (var site in sites.OrderBy(s => s.Caller, StringComparer.Ordinal)
                     .ThenBy(s => s.Member, StringComparer.Ordinal).Take(30))
            Console.WriteLine($"    CALL SITE: {site.Caller} -> {site.Member}");
        if (sites.Count > 30)
            Console.WriteLine($"    {sites.Count - 30} additional call site(s)");
    }

    private static bool IsLegacyXna3Color(TypeReference type) =>
        type.DeclaringType == null &&
        type.Namespace == "Microsoft.Xna.Framework.Graphics" &&
        type.Name == "Color" &&
        type.Scope is AssemblyNameReference assembly &&
        assembly.Name.Equals("Microsoft.Xna.Framework", StringComparison.OrdinalIgnoreCase) &&
        (assembly.Version == new Version(3, 0, 0, 0) ||
         assembly.Version == new Version(3, 1, 0, 0));

    private static string GetReplacementTypeName(TypeReference type) =>
        IsLegacyXna3Color(type) ? "Microsoft.Xna.Framework.Color" : type.FullName;

    private static (AssemblyNameReference assembly, HashSet<string> types)? LoadTypes(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        using var asm = AssemblyDefinition.ReadAssembly(path);
        var name = asm.Name;
        var reference = new AssemblyNameReference(name.Name, name.Version)
        {
            Culture = name.Culture,
            PublicKeyToken = name.PublicKeyToken
        };
        var types = new HashSet<string>(StringComparer.Ordinal);
        void Add(TypeDefinition type)
        {
            types.Add(type.FullName);
            foreach (var nested in type.NestedTypes) Add(nested);
        }
        foreach (var type in asm.MainModule.Types) Add(type);
        return (reference, types);
    }

    private static Dictionary<string, string> Parse(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--strip-strong-name", StringComparison.OrdinalIgnoreCase) ||
                args[i].Equals("--dry-run", StringComparison.OrdinalIgnoreCase) ||
                args[i].Equals("--whatif", StringComparison.OrdinalIgnoreCase) ||
                args[i].Equals("--normalize-architecture", StringComparison.OrdinalIgnoreCase))
            {
                result[args[i][2..]] = "true";
                continue;
            }
            if (!args[i].StartsWith("--") || i + 1 >= args.Length || args[i + 1].StartsWith("--"))
                throw new ArgumentException($"Expected --option value near '{args[i]}'");
            result[args[i][2..]] = args[++i];
        }
        return result;
    }
}

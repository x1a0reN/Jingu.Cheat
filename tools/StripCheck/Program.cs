using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;

// 用法：StripCheck <gameManagedDir> <pluginDll> [<pluginDll> ...]
//
// 工作原理：
//   1. 用 Mono.Cecil 加载每一个 plugin DLL；
//   2. 把 game Managed 目录注册为 AssemblyResolver 的搜索路径；
//   3. 遍历 Module.GetMemberReferences()，对每个 MethodReference / FieldReference
//      调用 .Resolve()；返回 null 即说明运行时找不到该 member（被 strip）；
//   4. 同时 Module.AssemblyReferences 中每个程序集也尝试 Resolve，
//      避免漏掉整张缺失程序集；
//   5. 输出报告。
//
// 这个工具只查“引用是否能在游戏目录解析到”，本身不需要任何运行时执行。

namespace JinguCheat.StripCheck;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "probe")
            return Probe.Run(args.Skip(1).ToArray());

        if (args.Length < 2)
        {
            Console.WriteLine("Usage: StripCheck <gameManagedDir> <pluginDll> [<pluginDll> ...]");
            Console.WriteLine("       StripCheck probe <gameManagedDir> <Assembly>!<Type>[!<Member>] [...]");
            return 2;
        }

        var managedDir = args[0];
        if (!Directory.Exists(managedDir))
        {
            Console.Error.WriteLine($"Managed dir not found: {managedDir}");
            return 2;
        }

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(managedDir);
        // 同时把每个插件目录加入搜索路径，方便 plugin -> plugin 的引用
        foreach (var p in args.Skip(1))
            resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(p))!);

        var readerParams = new ReaderParameters { AssemblyResolver = resolver };

        int failure = 0;
        foreach (var pluginPath in args.Skip(1))
        {
            Console.WriteLine();
            Console.WriteLine("==== {0} ====", Path.GetFileName(pluginPath));
            try
            {
                using var asm = AssemblyDefinition.ReadAssembly(pluginPath, readerParams);
                failure += AnalyzeAssembly(asm, resolver);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  [FATAL] cannot read assembly: {ex.Message}");
                failure++;
            }
        }

        Console.WriteLine();
        Console.WriteLine(failure == 0
            ? "OK: no missing API references detected."
            : $"FAIL: {failure} missing API references detected.");
        return failure == 0 ? 0 : 1;
    }

    private static int AnalyzeAssembly(AssemblyDefinition asm, IAssemblyResolver resolver)
    {
        // 已知假阳性：unsafe / SkipVerification 编译标记触发的程序集级 attribute。
        // 这些类型在 .NET Framework 4.x mscorlib 中存在，但在 Unity China 精简版被 strip。
        // 运行时 CLR 解析这些 module-level attribute 失败时会跳过而不抛异常，因此无害。
        var ignoredTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.Security.Permissions.SecurityPermissionAttribute",
            "System.Security.UnverifiableCodeAttribute",
            "System.Reflection.AssemblySettingsAttribute",
        };

        int failure = 0;

        foreach (var module in asm.Modules)
        {
            // 1) 全部依赖程序集是否解析得到
            foreach (var asmRef in module.AssemblyReferences)
            {
                try
                {
                    var resolved = resolver.Resolve(asmRef);
                    if (resolved == null)
                    {
                        Console.WriteLine($"  [MISSING ASM] {asmRef.FullName}");
                        failure++;
                    }
                }
                catch (AssemblyResolutionException)
                {
                    Console.WriteLine($"  [MISSING ASM] {asmRef.FullName}");
                    failure++;
                }
            }

            // 2) 全部 method / field 引用
            //    用 GetMemberReferences() 比 import-by-import 走类型快得多
            var methods = new HashSet<string>(StringComparer.Ordinal);
            var fields  = new HashSet<string>(StringComparer.Ordinal);
            var typeRefs = new HashSet<string>(StringComparer.Ordinal);

            foreach (var m in module.GetMemberReferences())
            {
                switch (m)
                {
                    case MethodReference mr:
                        if (ignoredTypes.Contains(mr.DeclaringType.FullName)) break;
                        if (!IsResolvable(mr, out var reasonM))
                            methods.Add($"  [MISSING METHOD] {Format(mr)}    | {reasonM}");
                        break;

                    case FieldReference fr:
                        if (ignoredTypes.Contains(fr.DeclaringType.FullName)) break;
                        if (!IsResolvable(fr, out var reasonF))
                            fields.Add($"  [MISSING FIELD ] {Format(fr)}    | {reasonF}");
                        break;
                }
            }

            foreach (var t in module.GetTypeReferences())
            {
                if (ignoredTypes.Contains(t.FullName)) continue;
                if (!IsResolvable(t, out var reasonT))
                    typeRefs.Add($"  [MISSING TYPE  ] {t.FullName}    | {reasonT}");
            }

            failure += typeRefs.Count + methods.Count + fields.Count;

            foreach (var line in typeRefs.OrderBy(s => s)) Console.WriteLine(line);
            foreach (var line in methods.OrderBy(s => s))  Console.WriteLine(line);
            foreach (var line in fields.OrderBy(s => s))   Console.WriteLine(line);
        }

        return failure;
    }

    private static bool IsResolvable(TypeReference t, out string reason)
    {
        reason = string.Empty;
        try
        {
            var def = t.Resolve();
            if (def == null) { reason = "Resolve() returned null"; return false; }
            return true;
        }
        catch (AssemblyResolutionException ex) { reason = "AsmRes: " + ex.Message; return false; }
        catch (Exception ex) { reason = ex.GetType().Name + ": " + ex.Message; return false; }
    }

    private static bool IsResolvable(MethodReference m, out string reason)
    {
        reason = string.Empty;
        try
        {
            var def = m.Resolve();
            if (def == null) { reason = "Resolve() returned null"; return false; }
            return true;
        }
        catch (AssemblyResolutionException ex) { reason = "AsmRes: " + ex.Message; return false; }
        catch (Exception ex) { reason = ex.GetType().Name + ": " + ex.Message; return false; }
    }

    private static bool IsResolvable(FieldReference f, out string reason)
    {
        reason = string.Empty;
        try
        {
            var def = f.Resolve();
            if (def == null) { reason = "Resolve() returned null"; return false; }
            return true;
        }
        catch (AssemblyResolutionException ex) { reason = "AsmRes: " + ex.Message; return false; }
        catch (Exception ex) { reason = ex.GetType().Name + ": " + ex.Message; return false; }
    }

    private static string Format(MethodReference m) =>
        $"{m.DeclaringType.FullName}::{m.Name}({string.Join(",", m.Parameters.Select(p => p.ParameterType.FullName))})";

    private static string Format(FieldReference f) =>
        $"{f.DeclaringType.FullName}::{f.Name}";
}

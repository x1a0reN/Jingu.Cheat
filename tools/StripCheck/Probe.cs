using System;
using System.IO;
using System.Linq;
using Mono.Cecil;

// 用法：StripCheck probe <gameManagedDir> <assembly>!<type>!<member> [...]
//
// 直接对游戏 Managed 目录做手工探针：检查某个 type / member 是否还存在。
// 用来在不写代码 / 不编译的前提下验证候选 API。

namespace JinguCheat.StripCheck;

internal static class Probe
{
    public static int Run(string[] args)
    {
        var managedDir = args[0];
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(managedDir);
        var rp = new ReaderParameters { AssemblyResolver = resolver };

        int fail = 0;
        foreach (var spec in args.Skip(1))
        {
            // 格式：Assembly!Type!member  或  Assembly!Type
            var parts = spec.Split('!');
            var asmName = parts[0];
            var typeName = parts.Length > 1 ? parts[1] : null;
            var memberName = parts.Length > 2 ? parts[2] : null;

            var path = Path.Combine(managedDir, asmName + ".dll");
            if (!File.Exists(path))
            {
                Console.WriteLine($"  MISS  {spec} (assembly file not found)");
                fail++; continue;
            }

            using var asm = AssemblyDefinition.ReadAssembly(path, rp);
            if (typeName == null)
            {
                Console.WriteLine($"  OK    {spec}");
                continue;
            }

            var t = asm.MainModule.GetType(typeName, true)?.Resolve();
            if (t == null)
            {
                Console.WriteLine($"  MISS  {spec} (type)");
                fail++; continue;
            }

            if (memberName == null)
            {
                Console.WriteLine($"  OK    {spec}");
                continue;
            }

            var members =
                t.Methods.Where(m => m.Name == memberName).Select(m => "M:" + m.FullName)
                .Concat(t.Fields.Where(f => f.Name == memberName).Select(f => "F:" + f.FullName))
                .Concat(t.Properties.Where(p => p.Name == memberName).Select(p => "P:" + p.FullName))
                .Concat(t.Events.Where(e => e.Name == memberName).Select(e => "E:" + e.FullName))
                .ToList();

            if (members.Count == 0)
            {
                Console.WriteLine($"  MISS  {spec} (member)");
                fail++;
            }
            else
            {
                foreach (var m in members)
                    Console.WriteLine($"  OK    {spec}    -> {m}");
            }
        }
        return fail == 0 ? 0 : 1;
    }
}

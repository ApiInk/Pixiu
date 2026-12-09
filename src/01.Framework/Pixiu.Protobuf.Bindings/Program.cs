using System.Text;

namespace Pixiu.Protobuf.Bindings;

/// <summary>
/// <c>Pixiu.Protobuf.Bindings</c> MSBuild 编译前命令行入口（支持 <c>--rsp</c> 响应文件以突破 Windows 32KB 命令行长度限制）。
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        var expandedArgs = ExpandResponseFiles(args);
        var protoPaths = new List<string>();
        var descriptorPaths = new List<string>();
        var mapPaths = new List<string>();
        string? outputPath = null;
        string? moduleName = null;

        for (var i = 0; i < expandedArgs.Count; i++)
        {
            var arg = expandedArgs[i];
            if (arg.StartsWith("--proto=", StringComparison.Ordinal))
            {
                AddSemicolonSplitPaths(arg["--proto=".Length..], protoPaths);
                continue;
            }
            if (arg.StartsWith("--descriptor=", StringComparison.Ordinal))
            {
                AddSemicolonSplitPaths(arg["--descriptor=".Length..], descriptorPaths);
                continue;
            }
            if (arg.StartsWith("--map=", StringComparison.Ordinal))
            {
                AddSemicolonSplitPaths(arg["--map=".Length..], mapPaths);
                continue;
            }
            if (arg.StartsWith("--out=", StringComparison.Ordinal))
            {
                outputPath = arg["--out=".Length..].Trim();
                continue;
            }
            if (arg.StartsWith("--module=", StringComparison.Ordinal))
            {
                moduleName = arg["--module=".Length..].Trim();
                continue;
            }

            switch (arg)
            {
                case "--proto" when i + 1 < expandedArgs.Count:
                    AddSemicolonSplitPaths(expandedArgs[++i], protoPaths);
                    break;
                case "--descriptor" when i + 1 < expandedArgs.Count:
                    AddSemicolonSplitPaths(expandedArgs[++i], descriptorPaths);
                    break;
                case "--map" when i + 1 < expandedArgs.Count:
                    AddSemicolonSplitPaths(expandedArgs[++i], mapPaths);
                    break;
                case "--out" when i + 1 < expandedArgs.Count:
                    outputPath = expandedArgs[++i].Trim();
                    break;
                case "--module" when i + 1 < expandedArgs.Count:
                    moduleName = expandedArgs[++i].Trim();
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            Console.Error.WriteLine("Pixiu.Protobuf.Bindings(1,1): error PIXIUPROTO000: 缺少必需参数 --out <output.g.cs>");
            return 1;
        }

        var protoFiles = new List<(string FilePath, string Content)>();
        foreach (var path in protoPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path)) continue;
            protoFiles.Add((path, File.ReadAllText(path, Encoding.UTF8)));
        }

        var descriptorFiles = new List<(string FilePath, byte[] Bytes)>();
        foreach (var path in descriptorPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path)) continue;
            descriptorFiles.Add((path, File.ReadAllBytes(path)));
        }

        var manifestFiles = new List<(string FilePath, string JsonContent)>();
        foreach (var path in mapPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path)) continue;
            manifestFiles.Add((path, File.ReadAllText(path, Encoding.UTF8)));
        }

        var result = ProtobufBindingCompiler.Compile(protoFiles, descriptorFiles, manifestFiles, moduleName);
        foreach (var diag in result.Diagnostics)
        {
            if (diag.IsError)
                Console.Error.WriteLine(diag.ToMsBuildString());
            else
                Console.WriteLine(diag.ToMsBuildString());
        }

        if (result.HasErrors)
        {
            return 1;
        }

        ProtobufBindingCompiler.WriteFileIfChanged(outputPath, result.GeneratedCSharpSource);
        return 0;
    }

    private static List<string> ExpandResponseFiles(string[] args)
    {
        var list = new List<string>(args.Length);
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--rsp" && i + 1 < args.Length)
            {
                var rspPath = args[++i];
                if (File.Exists(rspPath))
                {
                    foreach (var line in File.ReadAllLines(rspPath, Encoding.UTF8))
                    {
                        var clean = line.Trim().TrimStart('\uFEFF');
                        if (!string.IsNullOrWhiteSpace(clean))
                        {
                            list.Add(clean);
                        }
                    }
                }
            }
            else if (a.StartsWith('@') && a.Length > 1 && File.Exists(a[1..]))
            {
                foreach (var line in File.ReadAllLines(a[1..], Encoding.UTF8))
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        list.Add(line.Trim());
                    }
                }
            }
            else
            {
                list.Add(a);
            }
        }
        return list;
    }

    private static void AddSemicolonSplitPaths(string raw, List<string> target)
    {
        foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!string.IsNullOrWhiteSpace(part))
            {
                target.Add(part);
            }
        }
    }
}

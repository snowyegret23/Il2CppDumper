using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mono.Cecil;
using Metadata = Il2CppDumper.Metadata;

internal static class NativeDump
{
    public static async Task Verify(string binaryPath, string metadataPath, string mapPath)
    {
        string binary = Path.GetFullPath(binaryPath);
        using var input = File.OpenRead(binary);
        using var pe = new PEReader(input);
        var headers = pe.PEHeaders;
        var optional = headers.PEHeader ?? throw new InvalidDataException("Missing PE optional header.");
        Require(headers.CorHeader == null, "Expected a native PE image.");
        string map = mapPath == null ? null : File.ReadAllText(mapPath);
        var output = Directory.CreateTempSubdirectory("il2cpp-v111-");
        try
        {
            string log = await RunDumper(binary, Path.GetFullPath(metadataPath), output.FullName);
            foreach (string name in new[] { "CodeRegistration", "MetadataRegistration" })
            {
                var line = Regex.Match(log, @"(?m)^" + name + @" : ([0-9a-fA-F]+)\r?$");
                Require(line.Success, $"Missing automatic {name}.");
                ulong va = Convert.ToUInt64(line.Groups[1].Value, 16);
                Require(va > optional.ImageBase, $"Invalid {name} address.");
                ulong raw = FileOffset(va - optional.ImageBase, executable: false);
                CheckLinkedAddress("g_" + name, name, va);
                Console.WriteLine($"{name} VA 0x{va:X}, file offset 0x{raw:X}.");
            }

            using var script = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(output.FullName, "script.json")));
            var method = script.RootElement.GetProperty("ScriptMethod").EnumerateArray()
                .Single(m => m.GetProperty("Name").GetString() == "Example$$ExampleMethod");
            ulong rva = method.GetProperty("Address").GetUInt64();
            ulong offset = FileOffset(rva, executable: true);
            ulong vaMethod = optional.ImageBase + rva;
            CheckLinkedAddress("Example_ExampleMethod_m[0-9a-f]+", "ExampleMethod", vaMethod);
            string signature = method.GetProperty("Signature").GetString();
            Require(signature ==
                "int32_t Example__ExampleMethod (int32_t a, System_String_o* b, int32_t c, const MethodInfo* method);",
                $"Unexpected native ExampleMethod signature in script.json: {signature}");
            Require(script.RootElement.GetProperty("Addresses").EnumerateArray().Any(a => a.GetUInt64() == rva),
                "ExampleMethod is missing from the native function addresses.");
            string dump = File.ReadAllText(Path.Combine(output.FullName, "dump.cs"));
            Require(Regex.IsMatch(dump, $@"// RVA: 0x{rva:X} Offset: 0x{offset:X} VA: 0x{vaMethod:X}\s+public static int ExampleMethod\(int a, string b, int c = 42\)"),
                "dump.cs has the wrong ExampleMethod address or signature.");

            using var module = ModuleDefinition.ReadModule(Path.Combine(output.FullName, "DummyDll", "Example.exe"));
            var restored = module.GetType("Example").Methods.Single(m => m.Name == "ExampleMethod");
            Require(restored.ReturnType.FullName == "System.Int32" &&
                restored.Parameters.Select(p => (p.Name, p.ParameterType.FullName)).SequenceEqual(new[]
                {
                    ("a", "System.Int32"), ("b", "System.String"), ("c", "System.Int32")
                }) && Equals(restored.Parameters[2].Constant, 42), "DummyDll has the wrong ExampleMethod signature.");
            Require(MarkerValue(restored.MethodReturnType.CustomAttributes) == "out" &&
                MarkerValue(restored.Parameters[0].CustomAttributes) == "in", "Wrong return or parameter marker.");
            var address = restored.CustomAttributes.Single(a => a.AttributeType.FullName == "Il2CppDummyDll.AddressAttribute");
            ulong AddressField(string name) => Convert.ToUInt64((string)address.Fields.Single(f => f.Name == name).Argument.Value, 16);
            Require(AddressField("RVA") == rva && AddressField("VA") == vaMethod && AddressField("Offset") == offset,
                "DummyDll native addresses disagree with the PE and script.json.");

            string header = File.ReadAllText(Path.Combine(output.FullName, "il2cpp.h"));
            int bits = optional.Magic == PEMagic.PE32Plus ? 64 : 32;
            Require(header.Contains($"Native layout: metadata 111, {bits}-bit.") && header.Contains("genericParameterFlags"),
                "il2cpp.h has the wrong v111 native layout.");
            using var strings = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(output.FullName, "stringliteral.json")));
            var literal = script.RootElement.GetProperty("ScriptString").EnumerateArray()
                .First(s => s.GetProperty("Value").GetString() == "test");
            ulong stringRva = literal.GetProperty("Address").GetUInt64();
            FileOffset(stringRva, executable: false);
            Require(strings.RootElement.EnumerateArray().Any(s => s.GetProperty("value").GetString() == "test" &&
                Convert.ToUInt64(s.GetProperty("address").GetString(), 16) == stringRva), "Wrong addressed string literal.");
            Console.WriteLine($"v111 PE{bits} full dump passed. ExampleMethod RVA 0x{rva:X}, file offset 0x{offset:X}.");
        }
        finally
        {
            output.Delete(recursive: true);
        }

        void CheckLinkedAddress(string pattern, string name, ulong va)
        {
            if (map == null)
                return;
            var symbol = Regex.Match(map,
                $@"(?im)^[ \t]*[0-9a-f]+:[0-9a-f]+[ \t]+[?_]?(?:{pattern})(?:@@\S*)?[ \t]+([0-9a-f]+)\b");
            Require(symbol.Success, $"MSVC linker map has no {name} symbol.");
            ulong linkedVa = Convert.ToUInt64(symbol.Groups[1].Value, 16);
            Require(linkedVa == va, $"{name} VA 0x{va:X} differs from linker VA 0x{linkedVa:X}.");
        }

        ulong FileOffset(ulong rva, bool executable)
        {
            foreach (var section in headers.SectionHeaders)
            {
                ulong start = (uint)section.VirtualAddress;
                if (rva < start || rva - start >= (uint)Math.Min(section.VirtualSize, section.SizeOfRawData))
                    continue;
                ulong offset = (uint)section.PointerToRawData + (rva - start);
                Require(offset < (ulong)input.Length &&
                    section.SectionCharacteristics.HasFlag(SectionCharacteristics.MemExecute) == executable,
                    $"RVA 0x{rva:X} does not point to file-backed {(executable ? "code" : "data")}.");
                return offset;
            }
            throw new InvalidDataException($"RVA 0x{rva:X} lies outside the file-backed PE sections.");
        }
    }

    private static string MarkerValue(IEnumerable<CustomAttribute> attributes)
    {
        var marker = attributes.Single(a => a.AttributeType.FullName == "Example/MarkerAttribute");
        return (string)marker.ConstructorArguments.Single().Value;
    }

    private static async Task<string> RunDumper(string binary, string metadata, string output)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            ArgumentList = { typeof(Metadata).Assembly.Location, binary, metadata, output },
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start Il2CppDumper.");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException("Il2CppDumper timed out.\n" + await stdout);
        }
        string log = await stdout;
        Require(process.ExitCode == 0 && !log.Contains("ERROR:") && !log.Contains("Input CodeRegistration:"),
            $"Il2CppDumper exited with {process.ExitCode}.\n{log}");
        return log;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidDataException(message);
    }
}

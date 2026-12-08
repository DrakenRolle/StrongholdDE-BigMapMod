using System;
using Mono.Cecil;
using BigMapMod;

// usage: CecilTest <Assembly-CSharp.dll> <BigMapMod.Bridge.dll> <output.dll>
public static class Program
{
    public static int Main(string[] args)
    {
        DefaultAssemblyResolver resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(System.IO.Path.GetDirectoryName(args[0]));
        AssemblyDefinition asm = AssemblyDefinition.ReadAssembly(args[0], new ReaderParameters { AssemblyResolver = resolver });
        PatchCore.Run(asm, args[1], Console.WriteLine);
        asm.Write(args[2]);
        Console.WriteLine("written " + args[2]);
        return 0;
    }
}

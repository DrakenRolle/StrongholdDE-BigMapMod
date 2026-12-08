using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace BigMapMod
{
    /// <summary>
    /// Rewrites Assembly-CSharp in memory (nothing on disk is changed):
    ///  1. every P/Invoke into StrongholdDE.dll gets a managed stub that calls the big-map engine through
    ///     Bridge.Slots when one is active and the original P/Invoke otherwise;
    ///  2. the places where the game code assumes a 400 tile stride read Bridge fields instead;
    ///  3. sprite sorting orders go through Bridge so that they can be shifted for maps with many rows.
    /// </summary>
    public static class PatchCore
    {
        public const string VanillaSuffix = "__vanilla";

        public static void Run(AssemblyDefinition asm, string bridgeDllPath, Action<string> log)
        {
            ModuleDefinition module = asm.MainModule;
            AssemblyDefinition bridgeAsm = AssemblyDefinition.ReadAssembly(bridgeDllPath);
            TypeDefinition bridge = bridgeAsm.MainModule.GetType("BigMapMod.Bridge");
            Func<string, FieldReference> F = delegate (string name)
            {
                return module.ImportReference(bridge.Fields.First(f => f.Name == name));
            };
            Func<string, MethodReference> M = delegate (string name)
            {
                return module.ImportReference(bridge.Methods.First(m => m.Name == name));
            };

            int stubs = RedirectEngineCalls(module, F("Slots"));
            log("engine calls redirected: " + stubs);

            TypeDefinition gameMap = module.GetType("GameMap");
            TypeDefinition tilemaps = module.GetType("TilemapManager");
            TypeDefinition buffers = module.GetType("MemoryBuffers");
            int n = 0;
            n += Expect(ReplaceConst(Method(gameMap, ".ctor"), 400, F("MaxStride")), 2, "GameMap..ctor");
            n += Expect(ReplaceConst(Method(gameMap, "Start"), 400, F("MaxStride")), 1, "GameMap.Start");
            n += Expect(ReplaceConst(Method(gameMap, "createMap"), 400, F("Stride")), 2, "GameMap.createMap");
            n += Expect(ReplaceConst(Method(gameMap, "setGameCoordMapping"), 400, F("Stride")), 2, "GameMap.setGameCoordMapping");
            n += Expect(ReplaceConst(Method(gameMap, "wipeTiles"), 400, F("Stride")), 2, "GameMap.wipeTiles");
            n += Expect(ReplaceConst(Method(gameMap, "processTestMap"), 400, F("Stride")), 4, "GameMap.processTestMap");
            n += Expect(ReplaceConst(Method(gameMap, "mapGameTileToTilemapCoord"), 400, F("Stride")), 1, "GameMap.mapGameTileToTilemapCoord");

            n += Expect(ReplaceConst(Method(tilemaps, ".ctor"), 400, F("MaxStride")), 2, "TilemapManager..ctor (400)");
            n += Expect(ReplaceConst(Method(tilemaps, ".ctor"), 401, F("MaxRows1")), 1, "TilemapManager..ctor (401)");
            n += Expect(ReplaceConst(Method(tilemaps, ".ctor"), 500, F("DirtySize")), 2, "TilemapManager..ctor (500)");
            n += Expect(ReplaceConst(Method(tilemaps, "ResetTilemap"), 401, F("MaxRows1")), 1, "TilemapManager.ResetTilemap");
            int dirty = 0, mul = 0;
            foreach (MethodDefinition m in tilemaps.Methods.Where(m => m.HasBody && m.Name != ".ctor"))
            {
                dirty += ReplaceConst(m, 500, F("DirtySize"));
                mul += ReplaceConst(m, 1000, F("DirtyMul"));
            }
            n += Expect(dirty, 3, "TilemapManager dirty grid size") + Expect(mul, 5, "TilemapManager dirty packing");
            n += Expect(ReplaceConst(Method(buffers, ".ctor"), 5250000, F("TileBufferShorts")), 1, "MemoryBuffers..ctor");
            // object pool: one container per (row, column chunk)
            TypeDefinition pool = module.GetType("ObjectPool");
            n += Expect(ReplaceConst(Method(pool, ".ctor"), 8505, F("PoolSize")), 1, "ObjectPool..ctor");
            n += Expect(ReplaceConst(Method(pool, "getContainerID"), 21, F("PoolChunks")), 1, "ObjectPool.getContainerID");
            n += Expect(ReplaceConst(Method(pool, "setupPoolRows"), 21, F("PoolChunks")), 9, "ObjectPool.setupPoolRows");
            n += Expect(ReplaceConst(Method(pool, "filterRows"), 21, F("PoolChunks")), 5, "ObjectPool.filterRows");
            log("map size constants made variable: " + n);

            int sort = 0;
            MethodReference setSort = M("SetSort"), setTop = M("SetSortTop"), getSort = M("GetSort");
            foreach (TypeDefinition t in new[] { gameMap, tilemaps })
                foreach (MethodDefinition m in t.Methods.Where(m => m.HasBody))
                    sort += WrapSorting(m, setSort, setTop, getSort);
            log("sorting order accesses wrapped: " + sort);
            if (sort < 30)
                throw new InvalidOperationException("unexpected number of sorting order accesses: " + sort);
        }

        /// <summary>The game's size gate of its file lists (MapFileManager.GetFileInfoFromFileName: files larger than this
        /// are left out of every list of maps and saved games).</summary>
        public const int GameFileLimit = 5000000;

        /// <summary>
        /// Lets the file lists show files up to `bound` bytes instead of 5,000,000 (the site exists exactly once).
        /// Returns false, after an error line that names the consequence, if the site is not found exactly once;
        /// the game's code is then left as it is.
        /// </summary>
        public static bool RaiseFileLimit(ModuleDefinition module, int bound, Action<string> log, Action<string> error)
        {
            TypeDefinition files = module.GetType("MapFileManager");
            List<MethodDefinition> found = files == null ? new List<MethodDefinition>()
                : files.Methods.Where(m => m.Name == "GetFileInfoFromFileName" && m.HasBody).ToList();
            List<Instruction> sites = new List<Instruction>();
            if (found.Count == 1)
            {
                found[0].Body.SimplifyMacros();
                sites = found[0].Body.Instructions.Where(i => i.OpCode == OpCodes.Ldc_I4 && (int)i.Operand == GameFileLimit).ToList();
                if (sites.Count == 1)
                    sites[0].Operand = bound;
                found[0].Body.OptimizeMacros();
            }
            if (found.Count != 1 || sites.Count != 1)
            {
                error("file size limit NOT raised (MapFileManager.GetFileInfoFromFileName: " + found.Count + " methods, " + sites.Count +
                      " sites of 5000000, expected 1 each): maps and saved games larger than 5,000,000 bytes stay hidden from every " +
                      "list of the game (load map, load game, multiplayer, workshop); a full big map is larger than that");
                return false;
            }
            log("file size limit of the map and save lists: 5,000,000 -> " + bound.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " bytes");
            return true;
        }

        private static MethodDefinition Method(TypeDefinition type, string name)
        {
            List<MethodDefinition> found = type.Methods.Where(m => m.Name == name && m.HasBody).ToList();
            if (found.Count != 1)
                throw new InvalidOperationException(type.Name + "." + name + ": expected exactly one method, found " + found.Count);
            return found[0];
        }

        private static int Expect(int actual, int expected, string what)
        {
            if (actual != expected)
                throw new InvalidOperationException(what + ": expected " + expected + " sites, found " + actual + " (game version changed?)");
            return actual;
        }

        private static int ReplaceConst(MethodDefinition method, int value, FieldReference field)
        {
            method.Body.SimplifyMacros();
            int count = 0;
            foreach (Instruction ins in method.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ldc_I4 && (int)ins.Operand == value)
                {
                    ins.OpCode = OpCodes.Ldsfld;
                    ins.Operand = field;
                    count++;
                }
            }
            method.Body.OptimizeMacros();
            return count;
        }

        private static int WrapSorting(MethodDefinition method, MethodReference setSort, MethodReference setTop, MethodReference getSort)
        {
            int count = 0;
            method.Body.SimplifyMacros();
            foreach (Instruction ins in method.Body.Instructions)
            {
                if (ins.OpCode != OpCodes.Callvirt && ins.OpCode != OpCodes.Call)
                    continue;
                MethodReference target = ins.Operand as MethodReference;
                if (target == null || target.DeclaringType.FullName != "UnityEngine.Renderer")
                    continue;
                if (target.Name == "set_sortingOrder")
                {
                    Instruction prev = ins.Previous;
                    bool top = prev != null && prev.OpCode == OpCodes.Ldc_I4 && (int)prev.Operand >= 20000;
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = top ? setTop : setSort;
                    count++;
                }
                else if (target.Name == "get_sortingOrder")
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = getSort;
                    count++;
                }
            }
            method.Body.OptimizeMacros();
            return count;
        }

        private static int RedirectEngineCalls(ModuleDefinition module, FieldReference slots)
        {
            TypeDefinition ei = module.GetType("EngineInterface");
            List<MethodDefinition> externs = ei.Methods
                .Where(m => m.HasPInvokeInfo && m.PInvokeInfo.Module.Name == "StrongholdDE")
                .OrderBy(m => m.Name, StringComparer.Ordinal).ToList();
            if (externs.Count == 0 || externs.Count > 256)
                throw new InvalidOperationException("unexpected number of engine imports: " + externs.Count);
            if (externs.Select(m => m.Name).Distinct().Count() != externs.Count)
                throw new InvalidOperationException("overloaded engine imports are not supported");

            Dictionary<MethodDefinition, MethodDefinition> map = new Dictionary<MethodDefinition, MethodDefinition>();
            for (int idx = 0; idx < externs.Count; idx++)
            {
                MethodDefinition orig = externs[idx];
                string name = orig.Name;
                if (!string.IsNullOrEmpty(orig.PInvokeInfo.EntryPoint) && orig.PInvokeInfo.EntryPoint != name)
                    throw new InvalidOperationException("import " + name + " has a different entry point");

                MethodDefinition stub = new MethodDefinition(name,
                    MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, orig.ReturnType);
                foreach (ParameterDefinition p in orig.Parameters)
                    stub.Parameters.Add(new ParameterDefinition(p.Name, ParameterAttributes.None, p.ParameterType));

                orig.Name = name + VanillaSuffix;
                orig.PInvokeInfo.EntryPoint = name;

                stub.Body.InitLocals = true;
                VariableDefinition ptr = new VariableDefinition(module.TypeSystem.IntPtr);
                stub.Body.Variables.Add(ptr);
                ILProcessor il = stub.Body.GetILProcessor();
                Instruction big = il.Create(OpCodes.Nop);
                il.Emit(OpCodes.Ldsfld, slots);
                il.Emit(OpCodes.Ldc_I4, idx);
                il.Emit(OpCodes.Ldelem_I);
                il.Emit(OpCodes.Stloc, ptr);
                il.Emit(OpCodes.Ldloc, ptr);
                il.Emit(OpCodes.Brtrue, big);
                foreach (ParameterDefinition p in stub.Parameters)
                    il.Emit(OpCodes.Ldarg, p);
                il.Emit(OpCodes.Call, orig);
                il.Emit(OpCodes.Ret);
                il.Append(big);
                foreach (ParameterDefinition p in stub.Parameters)
                    il.Emit(OpCodes.Ldarg, p);
                il.Emit(OpCodes.Ldloc, ptr);
                CallSite site = new CallSite(orig.ReturnType) { CallingConvention = MethodCallingConvention.C };
                foreach (ParameterDefinition p in orig.Parameters)
                    site.Parameters.Add(new ParameterDefinition(p.ParameterType));
                il.Emit(OpCodes.Calli, site);
                il.Emit(OpCodes.Ret);
                stub.Body.OptimizeMacros();
                map[orig] = stub;
            }
            foreach (MethodDefinition stub in map.Values)
                ei.Methods.Add(stub);

            // every existing call of an import now has to go to its stub
            HashSet<MethodDefinition> stubSet = new HashSet<MethodDefinition>(map.Values);
            foreach (TypeDefinition type in module.GetTypes())
            {
                foreach (MethodDefinition method in type.Methods)
                {
                    if (!method.HasBody || stubSet.Contains(method))
                        continue;
                    foreach (Instruction ins in method.Body.Instructions)
                    {
                        MethodDefinition target = ins.Operand as MethodDefinition;
                        MethodDefinition stub;
                        if (target != null && map.TryGetValue(target, out stub))
                            ins.Operand = stub;
                    }
                }
            }
            return map.Count;
        }
    }
}

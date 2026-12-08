using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace BigMapMod
{
    /// <summary>
    /// A fingerprint of a method's IL, to make sure that a game method still is the one a hook was written for.
    /// Computed by the preloader with Mono.Cecil, which reads the same bytes in the game as offline, so the values do not
    /// depend on the runtime's reflection (Mono names some members differently than .NET, e.g. the accessors of
    /// two-dimensional arrays).
    ///
    /// Canonical text (stable; any change changes every pinned value in GameShapes):
    ///  - one line per instruction, lines separated by '\n', no trailing line break; a method without body: "";
    ///  - the opcode by its ECMA name, short and macro forms written as the long form: "br.s" -> "br", "ldloc.0" -> "ldloc",
    ///    "ldarg.1" -> "ldarg", "stloc.2" -> "stloc", "ldc.i4.5" / "ldc.i4.s 5" -> "ldc.i4 5", "ldc.i4.m1" -> "ldc.i4 -1";
    ///    Cecil's "ldelem.any" / "stelem.any" are written "ldelem" / "stelem" (System.Reflection.Emit's names);
    ///  - after one space the operand: integers in invariant decimal (ldc.i4.s signed, unaligned. unsigned), float and
    ///    double as "0x" and the IEEE bits in 8 / 16 lower-case hex digits, strings in double quotes as they are, switch:
    ///    the number of targets, types by their Name ("Int32", "List`1", "ObjPoolEntry[,]", "Int32&"), fields and methods
    ///    as "DeclaringTypeName::Name" (".ctor", "ObjPoolEntry[,]::Address");
    ///  - left out: branch targets, local and argument numbers, call site signatures (calli).
    /// The hash is FNV-1a (64 bit) over the UTF-16 code units of the text, 16 lower-case hex digits.
    /// Apart from floats this is the text the earlier reflection version (TileScan.cs IlShape) gave under .NET; the
    /// offline test compares both over the whole assembly.
    /// </summary>
    public static class IlShape
    {
        public static string Text(MethodDefinition m)
        {
            if (m == null || !m.HasBody)
                return "";
            StringBuilder sb = new StringBuilder();
            foreach (Instruction ins in m.Body.Instructions)
            {
                string name = ins.OpCode.Name;
                string operand = "";
                object o = ins.Operand;
                switch (ins.OpCode.OperandType)
                {
                    case OperandType.ShortInlineI:
                    case OperandType.InlineI:
                        operand = Convert.ToInt32(o, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
                        break;
                    case OperandType.InlineI8:
                        operand = Convert.ToInt64(o, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
                        break;
                    case OperandType.ShortInlineR:
                        operand = "0x" + BitConverter.ToInt32(BitConverter.GetBytes((float)o), 0).ToString("x8", CultureInfo.InvariantCulture);
                        break;
                    case OperandType.InlineR:
                        operand = "0x" + BitConverter.DoubleToInt64Bits((double)o).ToString("x16", CultureInfo.InvariantCulture);
                        break;
                    case OperandType.InlineSwitch:
                        Instruction[] targets = o as Instruction[];
                        operand = (targets != null ? targets.Length : 0).ToString(CultureInfo.InvariantCulture);
                        break;
                    case OperandType.InlineString:
                        operand = "\"" + o + "\"";
                        break;
                    case OperandType.InlineField:
                    case OperandType.InlineMethod:
                    case OperandType.InlineType:
                    case OperandType.InlineTok:
                        operand = Key(o);
                        break;
                    default:            // none, branch targets, locals, arguments, call site signatures
                        break;
                }
                Canonical(sb, name, operand);
            }
            return sb.ToString();
        }

        /// <summary>FNV-1a over the text, as 16 hex digits.</summary>
        public static string Hash(string text)
        {
            ulong h = 14695981039346656037UL;
            foreach (char c in text)
            {
                h ^= c;
                h *= 1099511628211UL;
            }
            return h.ToString("x16", CultureInfo.InvariantCulture);
        }

        public static string Hash(MethodDefinition m)
        {
            return Hash(Text(m));
        }

        /// <summary>"Type::Member" of every method of the type (nested types included) that has an instruction "line", sorted.</summary>
        public static List<string> Users(TypeDefinition type, string line)
        {
            List<string> found = new List<string>();
            foreach (MethodDefinition m in Methods(type))
            {
                foreach (string l in Text(m).Split('\n'))
                {
                    if (l == line)
                    {
                        found.Add(Key(m));
                        break;
                    }
                }
            }
            found.Sort(StringComparer.Ordinal);
            return found;
        }

        public static IEnumerable<MethodDefinition> Methods(TypeDefinition type)
        {
            foreach (MethodDefinition m in type.Methods)
                yield return m;
            foreach (TypeDefinition nested in type.NestedTypes)
            {
                foreach (MethodDefinition m in Methods(nested))
                    yield return m;
            }
        }

        /// <summary>Types by Name, fields and methods as "DeclaringTypeName::Name"; "?" for anything else.</summary>
        public static string Key(object member)
        {
            TypeReference t = member as TypeReference;
            if (t != null)
                return TypeName(t, false);
            MemberReference r = member as MemberReference;
            if (r != null)
                return (r.DeclaringType != null ? TypeName(r.DeclaringType, false) : "") + "::" + r.Name;
            return "?";
        }

        /// <summary>
        /// The name of a type as System.Type.Name gives it (full: with namespace, outer types "Outer/Inner" and generic
        /// arguments "List`1&lt;System.Int32&gt;"). Modifiers (modreq/modopt) and pinning are left out.
        /// </summary>
        public static string TypeName(TypeReference t, bool full)
        {
            ArrayType a = t as ArrayType;
            if (a != null)
                return TypeName(a.ElementType, full) + (a.IsVector ? "[]" : a.Rank == 1 ? "[*]" : "[" + new string(',', a.Rank - 1) + "]");
            if (t is ByReferenceType)
                return TypeName(((TypeSpecification)t).ElementType, full) + "&";
            if (t is PointerType)
                return TypeName(((TypeSpecification)t).ElementType, full) + "*";
            GenericInstanceType g = t as GenericInstanceType;
            if (g != null)
            {
                string n = TypeName(g.ElementType, full);
                if (!full)
                    return n;
                List<string> args = new List<string>();
                foreach (TypeReference arg in g.GenericArguments)
                    args.Add(TypeName(arg, true));
                return n + "<" + string.Join(",", args.ToArray()) + ">";
            }
            TypeSpecification spec = t as TypeSpecification;       // modreq, modopt, pinned, sentinel
            if (spec != null)
                return TypeName(spec.ElementType, full);
            if (!full || t is GenericParameter)
                return t.Name;
            if (t.DeclaringType != null)
                return TypeName(t.DeclaringType, true) + "/" + t.Name;
            return string.IsNullOrEmpty(t.Namespace) ? t.Name : t.Namespace + "." + t.Name;
        }

        private static void Canonical(StringBuilder sb, string name, string operand)
        {
            if (name == "ldelem.any")
                name = "ldelem";
            else if (name == "stelem.any")
                name = "stelem";
            else if (name.StartsWith("ldc.i4.", StringComparison.Ordinal) && name != "ldc.i4.s")
            {
                operand = name == "ldc.i4.m1" ? "-1" : name.Substring(7);
                name = "ldc.i4";
            }
            else if (name.EndsWith(".s", StringComparison.Ordinal))
                name = name.Substring(0, name.Length - 2);
            else if (name.Length > 6 && (name.StartsWith("ldloc.", StringComparison.Ordinal) || name.StartsWith("stloc.", StringComparison.Ordinal)
                                         || name.StartsWith("ldarg.", StringComparison.Ordinal)))
                name = name.Substring(0, 5);
            if (sb.Length > 0)
                sb.Append('\n');
            sb.Append(name);
            if (operand.Length > 0)
                sb.Append(' ').Append(operand);
        }
    }

    /// <summary>
    /// The preloader's part: computes every value GameShapes checks, on Assembly-CSharp as the preloader hands it to the
    /// game, and sizes the sprite pools at start when the plugin will not be able to let them grow.
    /// </summary>
    public static class ShapeScan
    {
        public const int GameGeneralPool = 16000, GameOrgPool = 4000;
        // Assumed cost of one pooled sprite object (Instantiate + poolThisObject + material), not measured: the plugin logs
        // the measured time of ObjectPool.fillObjectPools.
        private const int MicrosPerObjectLow = 20, MicrosPerObjectHigh = 50, KbPerObjectLow = 1, KbPerObjectHigh = 2;

        /// <summary>The value of every key of GameShapes.Keys() for this module (findings as "!..." values).</summary>
        public static ShapeSet Compute(ModuleDefinition module)
        {
            ShapeSet set = new ShapeSet();
            foreach (string key in GameShapes.Keys())
            {
                string v;
                try
                {
                    v = Value(module, key);
                }
                catch (Exception e)
                {
                    v = "!error " + e.GetType().Name;
                }
                set.Set(key, v);
            }
            return set;
        }

        private static string Value(ModuleDefinition module, string key)
        {
            string body = key.Substring(2);
            if (key.StartsWith("U:", StringComparison.Ordinal))
            {
                int bar = body.IndexOf('|');
                TypeDefinition type = module.GetType(body.Substring(0, bar));
                if (type == null)
                    return "!missing";
                return string.Join(",", IlShape.Users(type, body.Substring(bar + 1)).ToArray());
            }
            int dot = body.LastIndexOf('.');
            TypeDefinition t = module.GetType(body.Substring(0, dot));
            if (t == null)
                return "!missing";
            string name = body.Substring(dot + 1);
            if (key.StartsWith("F:", StringComparison.Ordinal))
            {
                FieldDefinition field = null;
                foreach (FieldDefinition f in t.Fields)
                {
                    if (f.Name == name)
                        field = f;
                }
                return field == null ? "!missing" : IlShape.TypeName(field.FieldType, true);
            }
            List<MethodDefinition> found = new List<MethodDefinition>();
            foreach (MethodDefinition m in t.Methods)
            {
                if (m.Name == name)
                    found.Add(m);
            }
            if (found.Count != 1)
                return found.Count == 0 ? "!missing" : "!ambiguous " + found.Count;
            MethodDefinition md = found[0];
            if (key.StartsWith("M:", StringComparison.Ordinal))
                return IlShape.Hash(md);
            if (key.StartsWith("S:", StringComparison.Ordinal))
            {
                List<string> ps = new List<string>();
                foreach (ParameterDefinition p in md.Parameters)
                    ps.Add(IlShape.TypeName(p.ParameterType, true));
                return IlShape.TypeName(md.ReturnType, true) + "(" + string.Join(",", ps.ToArray()) + ")";
            }
            return "!unknown key";
        }

        /// <summary>
        /// Computes the values, logs what is verified, sizes the sprite pools at start if PoolGrow will stay off, and
        /// returns the value for BIGMAP_SHAPES. Never throws: what cannot be computed is "not verified".
        /// </summary>
        public static string Run(ModuleDefinition module, int size, LimitSet limits, Action<string> info, Action<string> warn, Action<string> error)
        {
            ShapeSet set;
            try
            {
                set = Compute(module);
            }
            catch (Exception e)
            {
                warn("IL fingerprints could not be computed, the hooks that need them stay off: " + e);
                set = new ShapeSet();
            }
            foreach (string measure in GameShapes.Measures)
            {
                string p = GameShapes.Problem(set, measure);
                if (p == null)
                    info("fingerprints: " + measure + " verified");
                else
                    warn("fingerprints: " + measure + " NOT verified, its hook stays off: " + p);
            }
            if (GameShapes.Problem(set, GameShapes.Pools) != null)
            {
                try
                {
                    SizePoolsAtStart(module, set, size, limits ?? LimitSet.Game, warn, error);
                }
                catch (Exception e)
                {
                    // an optional step must not switch the whole mod off (PatcherEntry would throw the assembly away)
                    set.Set(GameShapes.PoolsKey, "!failed");
                    error("pools: the sprite pools can neither grow (see above) nor be sized at start (" + e.Message + "). They keep the " +
                          "game's 16000 / 4000 objects: on a big map with more objects in view than that, the game logs \"Pool Empty\" " +
                          "for every missing sprite and those objects stay invisible.");
                }
            }
            string value = set.Format();
            info("fingerprints handed to the game: " + set.Count + " values, " + value.Length + " characters");
            return value;
        }

        /// <summary>
        /// Fallback for PoolGrow: the pools get the ceilings of the session's largest engine at start (ObjectPool's
        /// constants 16000 in setupGeneralPrefabList and 4000 in setupOrgPrefabList, each exactly once). Nothing is
        /// changed unless both are found.
        /// </summary>
        public static void SizePoolsAtStart(ModuleDefinition module, ShapeSet set, int size, LimitSet limits, Action<string> warn, Action<string> error)
        {
            int general = limits.GeneralPoolCeiling(size), org = limits.OrgPoolCeiling(size);
            TypeDefinition pool = module.GetType("ObjectPool");
            List<Instruction> g = Sites(pool, "setupGeneralPrefabList", GameGeneralPool), o = Sites(pool, "setupOrgPrefabList", GameOrgPool);
            if (g.Count != 1 || o.Count != 1)
            {
                set.Set(GameShapes.PoolsKey, "!failed");
                error("pools: the sprite pools can neither grow (see above) nor be sized at start (ObjectPool.setupGeneralPrefabList: " +
                      g.Count + " sites of 16000, setupOrgPrefabList: " + o.Count + " sites of 4000, expected 1 each). They keep the game's " +
                      "16000 / 4000 objects: on a big map with more objects in view than that, the game logs \"Pool Empty\" for every missing " +
                      "sprite (thousands of times per tick) and those objects stay invisible.");
                return;
            }
            g[0].Operand = general;
            o[0].Operand = org;
            set.Set(GameShapes.PoolsKey, general.ToString(CultureInfo.InvariantCulture) + "," + org.ToString(CultureInfo.InvariantCulture));
            long extra = (long)(general - GameGeneralPool) + (org - GameOrgPool);
            warn("pools: the sprite pools cannot grow on demand in this game version, so they are sized at start for map size " + size +
                 " instead: general 16000 -> " + general + ", org 4000 -> " + org + " objects. That is " + extra + " more objects at every " +
                 "start of the game, also when no big map is played: estimated " + Seconds(extra * MicrosPerObjectLow) + "-" +
                 Seconds(extra * MicrosPerObjectHigh) + " s more start time and " + extra * KbPerObjectLow / 1024 + "-" +
                 extra * KbPerObjectHigh / 1024 + " MB more memory (assumed " + MicrosPerObjectLow + "-" + MicrosPerObjectHigh + " us and " +
                 KbPerObjectLow + "-" + KbPerObjectHigh + " KB per object; the plugin logs the measured time as \"pools: the game filled its sprite pools\"). " +
                 "A smaller MapSize lowers it.");
        }

        private static string Seconds(long micros)
        {
            return (micros / 100000 / 10.0).ToString("0.0", CultureInfo.InvariantCulture);
        }

        private static List<Instruction> Sites(TypeDefinition type, string method, int value)
        {
            List<Instruction> sites = new List<Instruction>();
            if (type == null)
                return sites;
            MethodDefinition m = null;
            int count = 0;
            foreach (MethodDefinition md in type.Methods)
            {
                if (md.Name == method && md.HasBody)
                {
                    m = md;
                    count++;
                }
            }
            if (count != 1)
                return sites;
            foreach (Instruction ins in m.Body.Instructions)
            {
                if (ins.OpCode.Code == Code.Ldc_I4 && ins.Operand is int && (int)ins.Operand == value)
                    sites.Add(ins);
            }
            return sites;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Harmony;

namespace MSCCoop;

// Installed by CoopMod.ModSetup and retained across session/menu transitions.
// This changes only the proven second-loop bound of exact MSCLoader1.4.2.410.
static class NativeMscUnloaderBoundGuard0316
{
    internal const string PatchId = "SatsumaCoop.NativeMscUnloaderBoundGuard0316";
    const string AssemblyIdentity = "MSCLoader, Version=1.4.2.410, Culture=neutral, PublicKeyToken=null";
    const string ModuleId = "5bd3748b-26a8-4a8a-8eed-2d030cd1192e";
    const int MethodToken = 100664121, BoundOffset = 0x009e;
    const string OriginalIl = "027b6802000439db00000028c002000a3ad1000000286400002b0a160c2b2006089a6fc700000a72572c0070285300000a2d0806089a283801000a0817580c08068e6932da286500002b7e07040004252d17267e06040004fe069d05000673c302000a258007040004286600002b286700002b0b160d2b257e9f00000407099a6fc700000a6f5800000a6ff901000a2c0807099a283801000a0917580d09068e6932d528c402000a6fc502000a728fe400706fbd00000a166fc602000a1680ef0000041780f000000416800d01000416800e010004284301000a28c702000a02167d680200042a";
    static HarmonyInstance harmony;
    static MethodInfo target;
    static bool installed;
    internal static bool Installed => installed;
    internal static bool BoundCorrected { get; private set; }
    internal static string Status { get; private set; } = "not installed";
    static readonly Dictionary<ushort, OpCode> Codes = MakeCodes();
    sealed class Expected
    {
        internal int Offset;
        internal OpCode Code;
        internal object Operand;
        internal int[] Targets;
    }

    internal static bool Install()
    {
        if (installed) return BoundCorrected;
        var method = FindTarget();
        if (!ExactOriginal(method)) { Status = "unsupported native method fingerprint"; return false; }
        var own = HarmonyInstance.Create(PatchId);
        bool complete = false;
        try
        {
            BoundCorrected = false;
            own.Patch(method, null, null, new HarmonyMethod(typeof(NativeMscUnloaderBoundGuard0316).GetMethod("Transpiler", BindingFlags.NonPublic | BindingFlags.Static)));
            if (!BoundCorrected) { Status = "incoming IL differs; native instructions retained"; return false; }
            target = method; harmony = own; installed = true; complete = true;
            Status = "exact second-loop bound corrected";
            return true;
        }
        finally
        {
            // Do not swallow a Harmony failure or unpatch other owners.
            if (!complete) { own.Unpatch(method, HarmonyPatchType.Transpiler, PatchId); BoundCorrected = false; }
        }
    }
    internal static void Disable()
    {
        installed = false; BoundCorrected = false;
        var own = harmony; var method = target; harmony = null; target = null;
        if (own != null && method != null) own.Unpatch(method, HarmonyPatchType.Transpiler, PatchId);
        Status = "disabled";
    }
    static MethodInfo FindTarget()
    {
        MethodInfo found = null;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.FullName != AssemblyIdentity || assembly.ManifestModule.ModuleVersionId.ToString() != ModuleId) continue;
            var type = assembly.GetType("MSCLoader.MSCUnloader", false);
            if (type == null) continue;
            var method = type.GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (found != null) return null;
            found = method;
        }
        return found;
    }
    static bool ExactOriginal(MethodInfo method)
    {
        if (method == null || method.IsStatic || !method.IsPrivate || method.ReturnType != typeof(void) || method.GetParameters().Length != 0 ||
            method.DeclaringType == null || method.DeclaringType.FullName != "MSCLoader.MSCUnloader" || method.DeclaringType.Assembly.FullName != AssemblyIdentity ||
            method.Module.ModuleVersionId.ToString() != ModuleId || method.MetadataToken != MethodToken) return false;
        var body = method.GetMethodBody();
        if (body == null || !body.InitLocals || body.MaxStackSize != 3 || body.ExceptionHandlingClauses.Count != 0 || body.LocalVariables.Count != 4) return false;
        for (int i = 0; i < 4; i++)
        {
            var local = body.LocalVariables[i];
            if (local.LocalIndex != i || local.IsPinned || local.LocalType.FullName != (i < 2 ? "UnityEngine.GameObject[]" : "System.Int32")) return false;
        }
        return Hex(body.GetILAsByteArray()) == OriginalIl;
    }
    static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var input = new List<CodeInstruction>(instructions);
        BoundCorrected = false;
        if (!ExactOriginal(original as MethodInfo)) { Status = "unsupported native method fingerprint"; return input; }
        if (!RewriteVerified(input, original, BoundOffset)) { Status = "incoming IL differs; native instructions retained"; return input; }
        BoundCorrected = true; Status = "exact second-loop bound corrected";
        return input;
    }
    // Shared pure matcher: tests also execute managed two-array loop fixtures.
    // The production transpiler can reach this only after ExactOriginal.
    static bool RewriteVerified(List<CodeInstruction> input, MethodBase original, int boundOffset)
    {
        var expected = Read(original);
        if (input.Count != expected.Count) return false;
        int change = -1;
        for (int i = 0; i < expected.Count; i++)
        {
            var want = expected[i]; var actual = input[i];
            if (actual == null || NormalBranch(actual.opcode) != NormalBranch(want.Code) || actual.blocks.Count != 0 || !OperandMatches(input, actual.operand, want, expected)) return false;
            if (want.Offset == boundOffset) change = i;
        }
        if (change < 1 || change + 3 >= input.Count || input[change].opcode != OpCodes.Ldloc_0 ||
            input[change - 1].opcode != OpCodes.Ldloc_3 || input[change + 1].opcode != OpCodes.Ldlen ||
            input[change + 2].opcode != OpCodes.Conv_I4 || NormalBranch(input[change + 3].opcode) != OpCodes.Blt) return false;
        // Keep the original instruction, labels, exception metadata and operand.
        // No jump, destruction, global reset, flag or event is inserted/reordered.
        input[change].opcode = OpCodes.Ldloc_1;
        return true;
    }
    // Harmony1.2 expands short branches before invoking transpilers. Compare
    // only this byte-width normalization; original branch targets must still match.
    static OpCode NormalBranch(OpCode code)
    {
        if (code == OpCodes.Br_S) return OpCodes.Br;
        if (code == OpCodes.Brfalse_S) return OpCodes.Brfalse;
        if (code == OpCodes.Brtrue_S) return OpCodes.Brtrue;
        if (code == OpCodes.Blt_S) return OpCodes.Blt;
        return code;
    }
    static bool OperandMatches(List<CodeInstruction> input, object actual, Expected want, List<Expected> expected)
    {
        if (want.Targets != null)
        {
            var labels = actual is Label ? new[] { (Label)actual } : actual as Label[];
            if (labels == null || labels.Length != want.Targets.Length) return false;
            for (int n = 0; n < labels.Length; n++)
            {
                int wanted = -1, found = -1;
                for (int i = 0; i < expected.Count; i++) if (expected[i].Offset == want.Targets[n]) wanted = i;
                for (int i = 0; i < input.Count; i++) if (input[i].labels.Contains(labels[n])) { if (found >= 0) return false; found = i; }
                if (found != wanted || found < 0) return false;
            }
            return true;
        }
        if (want.Code.OperandType == OperandType.InlineVar || want.Code.OperandType == OperandType.ShortInlineVar)
        {
            int index;
            if (actual is LocalBuilder) index = ((LocalBuilder)actual).LocalIndex;
            else if (actual is LocalVariableInfo) index = ((LocalVariableInfo)actual).LocalIndex;
            else if (actual is byte || actual is short || actual is ushort || actual is int) index = Convert.ToInt32(actual);
            else return false;
            return index == (int)want.Operand;
        }
        return Equals(actual, want.Operand);
    }
    static Dictionary<ushort, OpCode> MakeCodes()
    {
        var result = new Dictionary<ushort, OpCode>();
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            if (field.FieldType == typeof(OpCode)) { var code = (OpCode)field.GetValue(null); result[(ushort)code.Value] = code; }
        return result;
    }
    static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
    static List<Expected> Read(MethodBase method)
    {
        var bytes = method.GetMethodBody().GetILAsByteArray(); var result = new List<Expected>(); int p = 0;
        var module = method.Module;
        while (p < bytes.Length)
        {
            var row = new Expected { Offset = p };
            ushort value = bytes[p++]; if (value == 0xfe) value = (ushort)(0xfe00 | bytes[p++]);
            row.Code = Codes[value];
            switch (row.Code.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget: { int d = (sbyte)bytes[p++]; row.Targets = new[] { p + d }; break; }
                case OperandType.InlineBrTarget: { int d = BitConverter.ToInt32(bytes, p); p += 4; row.Targets = new[] { p + d }; break; }
                case OperandType.InlineMethod: row.Operand = module.ResolveMethod(BitConverter.ToInt32(bytes, p)); p += 4; break;
                case OperandType.InlineField: row.Operand = module.ResolveField(BitConverter.ToInt32(bytes, p)); p += 4; break;
                case OperandType.InlineType: row.Operand = module.ResolveType(BitConverter.ToInt32(bytes, p)); p += 4; break;
                case OperandType.InlineTok: row.Operand = module.ResolveMember(BitConverter.ToInt32(bytes, p)); p += 4; break;
                case OperandType.InlineString: row.Operand = module.ResolveString(BitConverter.ToInt32(bytes, p)); p += 4; break;
                case OperandType.ShortInlineI: row.Operand = (sbyte)bytes[p++]; break;
                case OperandType.InlineI: row.Operand = BitConverter.ToInt32(bytes, p); p += 4; break;
                case OperandType.InlineI8: row.Operand = BitConverter.ToInt64(bytes, p); p += 8; break;
                case OperandType.ShortInlineR: row.Operand = BitConverter.ToSingle(bytes, p); p += 4; break;
                case OperandType.InlineR: row.Operand = BitConverter.ToDouble(bytes, p); p += 8; break;
                case OperandType.ShortInlineVar: row.Operand = (int)bytes[p++]; break;
                case OperandType.InlineVar: row.Operand = (int)BitConverter.ToUInt16(bytes, p); p += 2; break;
                case OperandType.InlineSwitch: { int n = BitConverter.ToInt32(bytes, p); p += 4; int end = p + n * 4; row.Targets = new int[n]; for (int i = 0; i < n; i++) { row.Targets[i] = end + BitConverter.ToInt32(bytes, p); p += 4; } break; }
                default: throw new NotSupportedException("Unsupported exact native opcode operand");
            }
            result.Add(row);
        }
        return result;
    }
}

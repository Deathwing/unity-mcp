#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    // Read managed instructions at instruction boundaries. A token can occur in an integer
    // literal or switch table as well as a field operand. Only resolve actual field operands.
    internal static class TraceWriteSites
    {
        private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static;
        private static readonly Dictionary<short, OpCode> Opcodes = BuildOpcodes();

        private static Dictionary<short, OpCode> BuildOpcodes()
        {
            var result = new Dictionary<short, OpCode>();
            foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                if (f.GetValue(null) is OpCode op) result[op.Value] = op;
            return result;
        }

        internal static Map Inspect(Type owner, string member, Type writer)
        {
            FieldInfo field = null;
            for (var t = owner; t != null && field == null; t = t.BaseType)
                field = t.GetField(member, Declared);
            if (field == null) return ToolError.InvalidArgs("No managed field named " + member + " on " + owner.FullName + ".");

            var hits = new List<object>();
            var pending = new Stack<Type>();
            pending.Push(writer);
            int inspected = 0, unreadable = 0, bytes = 0;
            bool capped = false;
            while (pending.Count != 0 && !capped)
            {
                var type = pending.Pop();
                foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)) pending.Push(nested);
                var methods = new List<MethodBase>(type.GetMethods(Declared));
                methods.AddRange(type.GetConstructors(Declared));
                if (type.TypeInitializer != null && !methods.Contains(type.TypeInitializer)) methods.Add(type.TypeInitializer);
                foreach (var method in methods)
                {
                    if (inspected >= 2048 || bytes >= 4 * 1024 * 1024 || hits.Count >= 128) { capped = true; break; }
                    try
                    {
                        var il = method.GetMethodBody()?.GetILAsByteArray();
                        if (il == null) continue;
                        inspected++;
                        bytes += il.Length;
                        var typeArgs = type.IsGenericType ? type.GetGenericArguments() : null;
                        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
                        for (int p = 0; p < il.Length;)
                        {
                            int start = p;
                            short code = il[p++];
                            if (code == 0xfe) code = unchecked((short)(0xfe00 | il[p++]));
                            var op = Opcodes[code];
                            int size = OperandSize(op.OperandType, il, p);
                            if (size > il.Length - p) throw new BadImageFormatException();
                            if (op == OpCodes.Stfld || op == OpCodes.Stsfld || op == OpCodes.Ldflda || op == OpCodes.Ldsflda)
                            {
                                var operand = method.Module.ResolveField(BitConverter.ToInt32(il, p), typeArgs, methodArgs);
                                if (operand.Module == field.Module && operand.MetadataToken == field.MetadataToken)
                                {
                                    hits.Add(new Map
                                    {
                                        ["kind"] = op == OpCodes.Stfld || op == OpCodes.Stsfld ? "storeInstruction" : "fieldAddress",
                                        ["type"] = type.FullName, ["method"] = method.ToString(),
                                        ["ilOffset"] = start, ["opcode"] = op.Name
                                    });
                                    if (hits.Count >= 128) { capped = true; break; }
                                }
                            }
                            p += size;
                        }
                    }
                    catch (Exception) { unreadable++; }
                    if (capped) break;
                }
            }
            return new Map
            {
                ["evidence"] = "compiledCandidates", ["field"] = field.DeclaringType.FullName + "." + field.Name,
                ["writerType"] = writer.FullName, ["assembly"] = writer.Assembly.GetName().Name,
                ["methodsInspected"] = inspected, ["unreadableMethods"] = unreadable,
                ["truncated"] = capped, ["sites"] = hits
            };
        }

        private static int OperandSize(OperandType operand, byte[] il, int p)
        {
            switch (operand)
            {
                case OperandType.InlineNone: return 0;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar: return 1;
                case OperandType.InlineVar: return 2;
                case OperandType.InlineI8:
                case OperandType.InlineR: return 8;
                case OperandType.InlineSwitch:
                    int count = BitConverter.ToInt32(il, p);
                    if (count < 0) throw new BadImageFormatException();
                    return checked(4 + count * 4);
                case OperandType.InlineBrTarget:
                case OperandType.InlineField:
                case OperandType.InlineI:
                case OperandType.InlineMethod:
                case OperandType.InlineSig:
                case OperandType.InlineString:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                case OperandType.ShortInlineR: return 4;
                default: throw new BadImageFormatException("Unknown operand size.");
            }
        }
    }
}
#endif

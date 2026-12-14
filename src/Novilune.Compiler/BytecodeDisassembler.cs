using System.Text;

namespace Novilune.Compiler
{
    /// <summary>
    /// Formats a <see cref="LuaPrototype"/> into human-readable bytecode listing for debugging and tests.
    /// </summary>
    public static class BytecodeDisassembler
    {
        public static string Disassemble(LuaPrototype proto)
        {
            var sb = new StringBuilder();
            DisassembleInto(proto, sb, indent: 0);
            return sb.ToString();
        }

        static void DisassembleInto(LuaPrototype proto, StringBuilder sb, int indent)
        {
            string pad = new(' ', indent);
            sb.AppendLine($"{pad}; function {proto.SourceName} (params={proto.NumParams}, vararg={proto.IsVararg}, maxStack={proto.MaxStackSize}, code={proto.Code.Length}, consts={proto.Constants.Length}, upvalues={proto.Upvalues.Length})");

            for (var pc = 0; pc < proto.Code.Length; pc++)
            {
                var inst = proto.Code[pc];
                sb.Append($"{pad}  {pc:D4}  {inst.Op,-20} ");

                switch (inst.Op)
                {
                    case OpCode.LoadInteger:
                        sb.AppendLine($"R{inst.A}, {inst.SignedD}");
                        break;

                    case OpCode.LoadConstant:
                        {
                            var kStr = inst.D < proto.Constants.Length ? proto.Constants[inst.D].ToString() : "???";
                            sb.AppendLine($"R{inst.A}, K[{inst.D}] ; {kStr}");
                            break;
                        }

                    case OpCode.LoadConstantExtra:
                        {
                            var kIdx = pc + 1 < proto.Code.Length ? proto.Code[pc + 1].Ax : -1;
                            var kStr = (uint)kIdx < (uint)proto.Constants.Length ? proto.Constants[kIdx].ToString() : "???";
                            sb.AppendLine($"R{inst.A}, K[{kIdx}] ; {kStr}");
                            break;
                        }

                    case OpCode.ExtraArg:
                        sb.AppendLine($"Ax={inst.Ax}");
                        break;

                    case OpCode.LoadVariableArguments:
                        sb.AppendLine($"R{inst.A}, count={(inst.B == 0 ? "all" : (inst.B - 1).ToString())}");
                        break;

                    case OpCode.LoadVarargTable:
                        sb.AppendLine($"R{inst.A}");
                        break;

                    case OpCode.AddImmediateInt:
                    case OpCode.SubtractImmediateInt:
                    case OpCode.MultiplyImmediateInt:
                    case OpCode.LessThanImmediateInt:
                    case OpCode.LessThanOrEqualImmediateInt:
                    case OpCode.EqualImmediateInt:
                        sb.AppendLine($"R{inst.A}, R{inst.B}, {(sbyte)inst.C}");
                        break;

                    case OpCode.AddImmediateNumber:
                        {
                            var kStr = inst.C < proto.Constants.Length ? proto.Constants[inst.C].ToString() : "???";
                            sb.AppendLine($"R{inst.A}, R{inst.B}, K[{inst.C}] ; {kStr}");
                            break;
                        }

                    case OpCode.GetField:
                    case OpCode.GetSelf:
                        {
                            var kStr = inst.C < proto.Constants.Length ? proto.Constants[inst.C].ToString() : "???";
                            sb.AppendLine($"R{inst.A}, R{inst.B}, K[{inst.C}] ; {kStr}");
                            break;
                        }

                    case OpCode.SetField:
                        {
                            var kStr = inst.B < proto.Constants.Length ? proto.Constants[inst.B].ToString() : "???";
                            sb.AppendLine($"R{inst.A}, K[{inst.B}], R{inst.C} ; {kStr}");
                            break;
                        }

                    case OpCode.NewTable:
                        sb.AppendLine($"R{inst.A}, array={inst.B}, hash={inst.C}");
                        break;

                    case OpCode.SetList:
                        sb.AppendLine($"R{inst.A}, count={inst.B}, batch={inst.C}");
                        break;

                    case OpCode.Closure:
                        sb.AppendLine($"R{inst.A}, Proto[{inst.D}]");
                        break;

                    case OpCode.GetUpvalue:
                        sb.AppendLine($"R{inst.A}, U[{inst.B}]");
                        break;

                    case OpCode.SetUpvalue:
                        sb.AppendLine($"U[{inst.B}], R{inst.A}");
                        break;

                    case OpCode.GetTableUpvalue:
                        {
                            var kStr = inst.C < proto.Constants.Length ? proto.Constants[inst.C].ToString() : "???";
                            sb.AppendLine($"R{inst.A}, U[{inst.B}], K[{inst.C}] ; {kStr}");
                            break;
                        }

                    case OpCode.SetTableUpvalue:
                        {
                            var kStr = inst.B < proto.Constants.Length ? proto.Constants[inst.B].ToString() : "???";
                            sb.AppendLine($"U[{inst.A}], K[{inst.B}], R{inst.C} ; {kStr}");
                            break;
                        }

                    case OpCode.CloseUpvalues:
                        sb.AppendLine($">= R{inst.A}");
                        break;

                    case OpCode.SystemCall:
                        sb.AppendLine($"R{inst.A}, args={inst.B}, syscall=0x{inst.C:X2}");
                        break;

                    case OpCode.Jump:
                        sb.AppendLine($"{inst.SignedD:+#;-#;0} ; -> {pc + 1 + inst.SignedD:D4}");
                        break;

                    case OpCode.JumpIfFalse:
                    case OpCode.JumpIfTrue:
                    case OpCode.NumericForPrepare:
                    case OpCode.NumericForLoop:
                    case OpCode.GenericForLoop:
                        sb.AppendLine($"R{inst.A}, {inst.SignedD:+#;-#;0} ; -> {pc + 1 + inst.SignedD:D4}");
                        break;

                    case OpCode.GenericForCall:
                        sb.AppendLine($"R{inst.A}, vars={inst.C}");
                        break;

                    default:
                        sb.AppendLine($"A={inst.A}, B={inst.B}, C={inst.C}");
                        break;
                }
            }

            for (var i = 0; i < proto.ChildPrototypes.Length; i++)
            {
                sb.AppendLine();
                DisassembleInto(proto.ChildPrototypes[i], sb, indent + 2);
            }
        }
    }
}

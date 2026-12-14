using Novilune;
using Xunit;

namespace Novilune.Tests
{
    public sealed class InstructionTests
    {
        [Fact]
        public void AbcEncodingRoundTripsBoundaryValues()
        {
            var inst = Instruction.ABC(OpCode.Add, 255, 200, 128);
            Assert.Equal(OpCode.Add, inst.Op);
            Assert.Equal(255, inst.A);
            Assert.Equal(200, inst.B);
            Assert.Equal(128, inst.C);
        }

        [Fact]
        public void AdEncodingRoundTripsUnsignedAndSigned16Bit()
        {
            var unsignedInst = Instruction.AD(OpCode.LoadConstant, 7, 65535);
            Assert.Equal(OpCode.LoadConstant, unsignedInst.Op);
            Assert.Equal(7, unsignedInst.A);
            Assert.Equal(65535, unsignedInst.D);

            var negativeInst = Instruction.SignedAD(OpCode.JumpIfFalse, 3, -12345);
            Assert.Equal(OpCode.JumpIfFalse, negativeInst.Op);
            Assert.Equal(3, negativeInst.A);
            Assert.Equal(-12345, negativeInst.SignedD);

            var minInst = Instruction.SignedAD(OpCode.LoadInteger, 1, short.MinValue);
            Assert.Equal(short.MinValue, minInst.SignedD);
        }
    }
}

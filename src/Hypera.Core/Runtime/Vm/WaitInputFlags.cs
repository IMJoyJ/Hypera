using Hypera.Bytecode;

namespace Hypera.Runtime;

/// <summary>
/// Modifier bitflags encoded in the high byte of <see cref="Instruction.Aux"/> for <see cref="OpCode.WaitInput"/>,
/// keeping the low byte 100% compatible with <see cref="InputRequestKind"/>.
/// </summary>
[Flags]
public enum WaitInputFlags : ushort
{
    None = 0,
    HasDefault = 1 << 8,
    HasTimeout = 1 << 9,
    HasTimeoutMessage = 1 << 10,
    ButtonInventoryOnly = 1 << 11,  // BINPUT / BINPUTS / ONEBINPUT / ONEBINPUTS
    PrimitiveMouseKey = 1 << 12,    // INPUTMOUSEKEY
    AnyValue = 1 << 13,             // INPUTANY
    DisableMouseHitTest = 1 << 14,  // mouse == 0
    CanSkipWithMessageSkip = 1 << 15,
}

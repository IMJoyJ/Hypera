using Hypera.Bytecode;
using Hypera.Persistence;

namespace Hypera.Cli;

/// <summary>
/// Thin CLI facade over <see cref="BytecodeSerializer"/> ensuring 100% binary-identical <c>.heb</c> output with <c>Hypera.Core</c>.
/// </summary>
public static class HebBinaryCodec
{
    private static readonly BytecodeReadOptions AuthorSerializeOptions = new()
    {
        SoftLimitApprovalCallback = static _ => true,
    };

    public static void Write(Stream destination, BytecodeModule module) =>
        BytecodeSerializer.Serialize(module, destination, AuthorSerializeOptions);

    public static BytecodeModule Read(Stream source) =>
        BytecodeSerializer.Deserialize(source);

    public static BytecodeModule Read(Stream source, BytecodeReadOptions? options) =>
        BytecodeSerializer.Deserialize(source, options);
}

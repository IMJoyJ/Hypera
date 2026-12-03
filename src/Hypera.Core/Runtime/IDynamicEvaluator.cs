using Hypera.Bytecode;

namespace Hypera.Runtime;

/// <summary>
/// Pluggable runtime dynamic expression and <c>FORM</c>-string evaluator hook for <see cref="EmueraEngine"/>.
/// Used by <c>DynamicEval*</c> opcodes (<c>PRINTFORMS</c>, <c>STRFORM</c>, <c>RETURNFORM</c>, <c>GETVAR</c>, <c>GETVARS</c>, <c>SETVAR</c>, <c>EXISTVAR</c>)
/// with full visibility into both global variables and the active <see cref="CallFrame"/>'s local/dynamic/ref slots.
/// </summary>
public interface IDynamicEvaluator
{
    long EvaluateIntExpression(EmueraEngine engine, CallFrame? activeFrame, string expression);

    string EvaluateStrExpression(EmueraEngine engine, CallFrame? activeFrame, string expression);

    string EvaluateStrForm(EmueraEngine engine, CallFrame? activeFrame, string formTemplate);

    long GetVariableInt(EmueraEngine engine, CallFrame? activeFrame, string variableExpression);

    string GetVariableStr(EmueraEngine engine, CallFrame? activeFrame, string variableExpression);

    void SetVariableInt(EmueraEngine engine, CallFrame? activeFrame, string variableExpression, long value);

    void SetVariableReal(EmueraEngine engine, CallFrame? activeFrame, string variableExpression, double value);

    void SetVariableStr(EmueraEngine engine, CallFrame? activeFrame, string variableExpression, string value);

    long VariableExists(EmueraEngine engine, CallFrame? activeFrame, string variableName);

    long VariableCellExists(EmueraEngine engine, CallFrame? activeFrame, string variableCellExpression, long flag);
}

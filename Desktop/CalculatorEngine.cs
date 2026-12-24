using System.Globalization;

namespace CampusLink.App;

internal sealed class CalculatorEngine
{
    private string _input = "0";
    private decimal _accumulator;
    private string? _operation;
    private bool _startNew = true;
    private bool _error;
    private decimal _memory;
    private bool _hasMemory;
    private readonly List<string> _history = [];

    public string Display => _input;
    public string Expression { get; private set; } = "";
    public string? UnlockCandidate => !_error && !_startNew && _operation is null &&
        Expression.Length == 0 && _input.Length is >= 6 and <= 10 && _input.All(char.IsDigit)
            ? _input : null;
    public bool HasMemory => _hasMemory;
    public string MemoryDisplay => _hasMemory ? Format(_memory) : "Memory is empty";
    public IReadOnlyList<string> History => _history.AsReadOnly();

    public void Press(string key)
    {
        if (_error && key is not "C" and not "CE") ClearAll();
        try
        {
            if (key.Length == 1 && char.IsDigit(key[0]))
            {
                Digit(key);
                return;
            }

            switch (key)
            {
                case ".":
                    if (_startNew) { _input = "0"; _startNew = false; }
                    if (!_input.Contains('.')) _input += ".";
                    break;
                case "C": ClearAll(); break;
                case "CE": _input = "0"; _startNew = true; _error = false; break;
                case "⌫":
                    if (!_startNew)
                        _input = _input.Length <= 1 || (_input.Length == 2 && _input[0] == '-')
                            ? "0" : _input[..^1];
                    break;
                case "+": case "−": case "×": case "÷": Binary(key); break;
                case "=": Equals(); break;
                case "+/−": SetValue(-Current); break;
                case "%": SetValue(_operation is null ? Current / 100 : _accumulator * Current / 100); break;
                case "1/x":
                    if (Current == 0) throw new DivideByZeroException();
                    SetValue(1 / Current);
                    break;
                case "x²": SetValue(Current * Current); break;
                case "√x":
                    if (Current < 0) { SetError("Invalid input"); break; }
                    SetValue((decimal)Math.Sqrt((double)Current));
                    break;
                case "MC": _memory = 0; _hasMemory = false; break;
                case "MR": case "M⌄": if (_hasMemory) SetValue(_memory); break;
                case "M+": _memory += Current; _hasMemory = true; break;
                case "M−": _memory -= Current; _hasMemory = true; break;
                case "MS": _memory = Current; _hasMemory = true; break;
            }
        }
        catch (DivideByZeroException) { SetError("Cannot divide by zero"); }
        catch (OverflowException) { SetError("Result too large"); }
    }

    private decimal Current => decimal.Parse(_input, CultureInfo.InvariantCulture);

    private void Digit(string digit)
    {
        if (_startNew)
        {
            _input = digit;
            _startNew = false;
            if (_operation is null) Expression = "";
        }
        else if (_input.Replace("-", "").Replace(".", "").Length < 16)
            _input = _input == "0" ? digit : _input + digit;
    }

    private void Binary(string operation)
    {
        if (_operation is not null && !_startNew)
            _accumulator = Calculate(_accumulator, Current, _operation);
        else if (_operation is null)
            _accumulator = Current;

        _operation = operation;
        _input = Format(_accumulator);
        Expression = $"{_input} {operation}";
        _startNew = true;
    }

    private void Equals()
    {
        if (_operation is null) { _startNew = true; return; }
        var right = Current;
        var expression = $"{Format(_accumulator)} {_operation} {Format(right)} =";
        var result = Calculate(_accumulator, right, _operation);
        SetValue(result);
        Expression = expression;
        _history.Insert(0, $"{expression} {_input}");
        if (_history.Count > 20) _history.RemoveAt(_history.Count - 1);
        _operation = null;
    }

    private static decimal Calculate(decimal left, decimal right, string operation) => operation switch
    {
        "+" => left + right,
        "−" => left - right,
        "×" => left * right,
        "÷" => right == 0 ? throw new DivideByZeroException() : left / right,
        _ => right
    };

    private void SetValue(decimal value)
    {
        _input = Format(value);
        _startNew = true;
    }

    private static string Format(decimal value) => value.ToString("G29", CultureInfo.InvariantCulture);

    private void SetError(string message)
    {
        _input = message;
        _error = true;
        _operation = null;
        Expression = "";
        _startNew = true;
    }

    private void ClearAll()
    {
        _input = "0";
        _accumulator = 0;
        _operation = null;
        _startNew = true;
        _error = false;
        Expression = "";
    }
}

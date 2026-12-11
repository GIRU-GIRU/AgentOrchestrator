using System.Text;

namespace AgentManager.Orchestrator;

public sealed class CapturedOutput : OrchOutput
{
    private readonly StringBuilder _text = new();

    public override void Write(string text)
    {
        _text.Append(text);
    }

    public string Take()
    {
        var text = _text.ToString();
        _text.Clear();
        return text;
    }

    public override string ToString()
    {
        return _text.ToString();
    }
}

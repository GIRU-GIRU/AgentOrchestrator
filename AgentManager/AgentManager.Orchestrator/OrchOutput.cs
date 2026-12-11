using System.Text;

namespace AgentManager.Orchestrator;

/// <summary>A text stream as Python's print sees it; the real one encodes like Python's sys.stdout / sys.stderr would.</summary>
public abstract class OrchOutput
{
    public abstract void Write(string text);

    public virtual void Flush()
    {
    }

    public void Print(string text)
    {
        Write(text + "\n");
    }
}

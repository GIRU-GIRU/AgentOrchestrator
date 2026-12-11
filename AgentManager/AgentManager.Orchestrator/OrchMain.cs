using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator;

/// <summary>What the Python interpreter adds around main(): SystemExit's message and code, a traceback line and exit 1 for anything uncaught.</summary>
public static class OrchMain
{
    public static int Run(string[] args, OrchEnvironment env, OrchPaths? paths = null)
    {
        try
        {
            var orchestrator = new Orchestrator(env, paths ?? OrchPaths.Resolve(env));
            return orchestrator.main(args);
        }
        catch (OrchExit exit)
        {
            env.Err.Print(exit.Message);
            return exit.Code;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var type = exception is PyException py ? py.PythonType : exception is Microsoft.Data.Sqlite.SqliteException ? "sqlite3.OperationalError" : exception.GetType().Name;
            var message = exception is Microsoft.Data.Sqlite.SqliteException ? Orchestrator.ExceptionRepr(exception) : exception.Message;
            env.Err.Print("Traceback (most recent call last):\n  File \"orch.exe\", in main\n" + type + ": " + message);
            return 1;
        }
        finally
        {
            env.Out.Flush();
            env.Err.Flush();
        }
    }
}

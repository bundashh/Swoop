namespace Swoop.Ui;

/// <summary>The --once front end. Questions are answered on the console; anything but "y" is No.</summary>
public sealed class ConsoleUi : IAgentUi
{
    readonly TextReader? _input;

    public ConsoleUi(TextReader? input = null) => _input = input;

    public void Status(string text) => Console.WriteLine($"  .. {text}");
    public void Say(string text) => Console.WriteLine(text);
    public void Log(string line) => Console.WriteLine($"     {line}");

    public async Task<bool> ConfirmAsync(string what, CancellationToken ct)
    {
        Console.Write($"Allow: {what}  [y/N] ");
        var answer = await ReadAsync(ct);
        return answer?.Trim().ToLowerInvariant() is "y" or "yes";
    }

    public async Task<string?> AskAsync(string question, CancellationToken ct)
    {
        Console.Write($"{question} ");
        var answer = await ReadAsync(ct);
        return string.IsNullOrWhiteSpace(answer) ? null : answer.Trim();
    }

    async Task<string?> ReadAsync(CancellationToken ct)
    {
        var input = _input;
        if (input == null)
        {
            // Redirected input is not the owner at the keyboard.
            if (Console.IsInputRedirected) { Console.WriteLine("(no console, answering no)"); return null; }
            // Drop keys typed before the question, including any the agent typed into this window.
            while (Console.KeyAvailable) Console.ReadKey(true);
            input = Console.In;
        }
        try { return await Task.Run(input.ReadLine, ct).WaitAsync(ct); }
        catch (OperationCanceledException) { return null; }
    }
}

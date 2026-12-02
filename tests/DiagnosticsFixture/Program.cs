using BgDesk;

if (args[0] == "status") { Thread.Sleep(Timeout.Infinite); return; }
Diagnostics.StartForTests("fixture", args[1], long.Parse(args[2]), int.Parse(args[3]));
Diagnostics.Info("fixture.start");
Diagnostics.Debug("fixture.debug");
switch (args[0])
{
    case "write":
        for (var i = 0; i < int.Parse(args[4]); i++) Diagnostics.Info("fixture.event", i);
        break;
    case "failure":
        Diagnostics.Failure("fixture.failure", new InvalidOperationException("secret-typed-token"));
        break;
    case "crash":
        throw new InvalidOperationException("secret-typed-token");
    case "hang":
        Console.WriteLine("started");
        Thread.Sleep(Timeout.Infinite);
        break;
    case "probe":
        Environment.ExitCode = DiagnosticProbe.Run(Environment.ProcessPath!, 800);
        break;
}
Console.WriteLine("completed");

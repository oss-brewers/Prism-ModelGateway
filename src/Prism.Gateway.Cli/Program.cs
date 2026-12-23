using Prism.Gateway.Cli;

#pragma warning disable RS0030 // The tool's entry point is the one place that writes to the console.
return await CliHost.RunAsync(args, Console.Out, Console.Error);
#pragma warning restore RS0030

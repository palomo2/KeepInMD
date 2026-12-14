using KeepInMD.Cli;

// keepinmd entry point (contracts §2): all logic lives in CliApp so tests
// drive the same command graph through an injected CliHost.
return await new CliApp().RunAsync(args);

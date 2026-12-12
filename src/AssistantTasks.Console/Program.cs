// assistant-tasks.exe. Output is Unicode to a console and UTF-8 when redirected (see ConsoleText).
return AssistantTasks.Cli.Run(args, new AssistantTasks.CliHost { Out = WinBackground.ConsoleText.Out, Err = WinBackground.ConsoleText.Error });

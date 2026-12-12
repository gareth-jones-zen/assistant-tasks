// assistant-tasks-background.exe: no window, ever. What the scheduled task runs (`run`, unattended); its log is the settings' log_file.
return AssistantTasks.Cli.Run(args, new AssistantTasks.CliHost { Out = TextWriter.Null, Err = TextWriter.Null, Background = true });

# Quick start

A working chat client in fewer than 10 lines of application code (`Program.cs`).

- **No key:** `dotnet run` answers from a scripted model, so the sample runs anywhere.
- **A real model:** set `Prism__Gateway__Secrets__anthropic` to an Anthropic API key, then `dotnet run`.

The same code works with `AddOpenAI()` and `AddOllama()`. For Ollama, set `Prism:Gateway:Connections:ollama:AllowInsecureTransport` to true, because its local endpoint is plain HTTP.

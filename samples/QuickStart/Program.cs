// The quick start of Prism Gateway (design 01, section 5): a working chat client in fewer than 10 lines of application code.
// With no key in configuration (Prism:Gateway:Secrets:anthropic) it answers from a scripted model, so it runs anywhere.
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Prism.Gateway;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddPrismGateway(builder.Configuration, o => o.Tenancy.SingleTenant()).AddAnthropic().UseScriptedModelWhenNoKey(builder.Configuration);
using var host = builder.Build();
var gateway = host.Services.GetRequiredService<IModelGateway>();
IChatClient chat = await gateway.GetChatClientAsync(ModelRequest.For("anthropic/claude-sonnet-5-5", feature: "quickstart"), default);
Console.WriteLine(await chat.GetResponseAsync("Say hello in three words."));

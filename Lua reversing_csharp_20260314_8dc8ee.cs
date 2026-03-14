using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Discord;
using Discord.WebSocket;
using Discord.Commands;
using Microsoft.Extensions.DependencyInjection;
using UltimateFusionDeobfuscator;

namespace DeobfBot
{
    public class Program
    {
        private DiscordSocketClient _client;
        private CommandService _commands;
        private IServiceProvider _services;
        public static DateTime StartTime = DateTime.UtcNow;

        public static Task Main(string[] args) => new Program().MainAsync();

        public async Task MainAsync()
        {
            var config = new DiscordSocketConfig
            {
                GatewayIntents = GatewayIntents.AllUnprivileged | GatewayIntents.MessageContent,
                LogLevel = LogSeverity.Info
            };

            _client = new DiscordSocketClient(config);
            _commands = new CommandService(new CommandServiceConfig
            {
                LogLevel = LogSeverity.Info,
                DefaultRunMode = RunMode.Async
            });

            _services = new ServiceCollection()
                .AddSingleton(_client)
                .AddSingleton(_commands)
                .BuildServiceProvider();

            string token = File.ReadAllText("token.txt").Trim();

            _client.Log += LogAsync;
            _client.Ready += OnReadyAsync;

            await RegisterCommandsAsync();
            await _client.LoginAsync(TokenType.Bot, token);
            await _client.StartAsync();

            await Task.Delay(-1);
        }

        private Task LogAsync(LogMessage msg)
        {
            Console.WriteLine(msg.ToString());
            return Task.CompletedTask;
        }

        private async Task OnReadyAsync()
        {
            Console.WriteLine($"✅ Bot connected as {_client.CurrentUser.Username}");
            await _client.SetGameAsync("!help | Lua Deobfuscator");
        }

        private async Task RegisterCommandsAsync()
        {
            _client.MessageReceived += HandleCommandAsync;
            await _commands.AddModuleAsync<DeobfuscationModule>(_services);
        }

        private async Task HandleCommandAsync(SocketMessage arg)
        {
            var message = arg as SocketUserMessage;
            if (message == null || message.Author.IsBot) return;

            int argPos = 0;
            if (message.HasStringPrefix("!", ref argPos) || message.HasMentionPrefix(_client.CurrentUser, ref argPos))
            {
                var context = new SocketCommandContext(_client, message);
                var result = await _commands.ExecuteAsync(context, argPos, _services);
                if (!result.IsSuccess && result.Error != CommandError.UnknownCommand)
                {
                    await context.Channel.SendMessageAsync($"❌ Error: {result.ErrorReason}");
                }
            }
        }
    }

    public class DeobfuscationModule : ModuleBase<SocketCommandContext>
    {
        private static readonly Dictionary<ulong, DateTime> _cooldowns = new();
        private static readonly TimeSpan CooldownTime = TimeSpan.FromSeconds(30);

        [Command("deobf")]
        [Summary("Deobfuscate a Lua script")]
        public async Task DeobfuscateAsync([Remainder] string code = null)
        {
            // Cooldown check
            if (_cooldowns.TryGetValue(Context.User.Id, out var lastUsed))
            {
                var timeSince = DateTime.UtcNow - lastUsed;
                if (timeSince < CooldownTime)
                {
                    var remaining = CooldownTime - timeSince;
                    await ReplyAsync($"⏳ Please wait {remaining.Seconds} seconds.");
                    return;
                }
            }
            _cooldowns[Context.User.Id] = DateTime.UtcNow;

            await Context.Channel.TriggerTypingAsync();

            string scriptCode = code;
            string fileName = "script.lua";

            // Handle attachments
            if (Context.Message.Attachments.Count > 0)
            {
                var attachment = Context.Message.Attachments.First();
                if (!attachment.Filename.EndsWith(".lua") && !attachment.Filename.EndsWith(".txt"))
                {
                    await ReplyAsync("❌ Only .lua or .txt files are allowed.");
                    return;
                }

                fileName = attachment.Filename;
                using var http = new HttpClient();
                try
                {
                    scriptCode = await http.GetStringAsync(attachment.Url);
                }
                catch
                {
                    await ReplyAsync("❌ Failed to download file.");
                    return;
                }
            }
            else if (string.IsNullOrWhiteSpace(scriptCode))
            {
                await ReplyAsync("❌ Please provide Lua code or attach a file.\nUsage: `!deobf <code>`");
                return;
            }

            if (scriptCode.Length > 500000)
            {
                await ReplyAsync("❌ Script too large (max 500KB).");
                return;
            }

            var statusMsg = await ReplyAsync("🔄 Processing...");

            string tempInput = Path.GetTempFileName() + ".lua";
            string tempOutput = Path.GetTempFileName() + ".lua";

            try
            {
                await File.WriteAllTextAsync(tempInput, scriptCode);

                var deobf = new FusionDeobfuscator(tempInput, tempOutput);
                var success = await deobf.Run();

                await statusMsg.DeleteAsync();

                if (!success)
                {
                    await ReplyAsync("❌ Deobfuscation failed.");
                    return;
                }

                // Send result
                if (File.Exists(tempOutput))
                {
                    string result = await File.ReadAllTextAsync(tempOutput);
                    if (result.Length > 1900)
                    {
                        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(result));
                        await Context.Channel.SendFileAsync(ms, "deobfuscated.lua", 
                            $"✅ Deobfuscated: {fileName}");
                    }
                    else
                    {
                        await ReplyAsync($"```lua\n{result}\n```");
                    }
                }

                // Send report
                string reportPath = Path.ChangeExtension(tempOutput, ".report.json");
                if (File.Exists(reportPath))
                {
                    using var ms = new MemoryStream(File.ReadAllBytes(reportPath));
                    await Context.Channel.SendFileAsync(ms, "report.json");
                }
            }
            catch (Exception ex)
            {
                await statusMsg.DeleteAsync();
                await ReplyAsync($"❌ Error: {ex.Message}");
            }
            finally
            {
                try { File.Delete(tempInput); } catch { }
                try { File.Delete(tempOutput); } catch { }
                try { File.Delete(Path.ChangeExtension(tempOutput, ".report.json")); } catch { }
            }
        }

        [Command("analyze")]
        [Summary("Analyze a Lua script")]
        public async Task AnalyzeAsync([Remainder] string code = null)
        {
            await Context.Channel.TriggerTypingAsync();

            string scriptCode = code;

            if (Context.Message.Attachments.Count > 0)
            {
                var attachment = Context.Message.Attachments.First();
                using var http = new HttpClient();
                scriptCode = await http.GetStringAsync(attachment.Url);
            }
            else if (string.IsNullOrWhiteSpace(scriptCode))
            {
                await ReplyAsync("❌ Please provide code or attach a file.");
                return;
            }

            try
            {
                var artifacts = UniversalDetector.Detect(scriptCode);
                var weAreDevs = WeAreDevsDecoder.ExtractEncodedStrings(scriptCode);
                var decoded = WeAreDevsDecoder.DecodeAllStrings(weAreDevs);
                
                var urls = new List<string>();
                foreach (var str in decoded) urls.AddRange(str.DetectedUrls);
                
                var directUrls = Regex.Matches(scriptCode, @"https?://[^\s""'<>]+");
                foreach (Match m in directUrls)
                    if (!urls.Contains(m.Value)) urls.Add(m.Value);

                var embed = new EmbedBuilder()
                    .WithTitle("🔍 Analysis Results")
                    .WithColor(Color.Blue)
                    .AddField("Type", artifacts.DetectedType, true)
                    .AddField("Obfuscators", artifacts.DetectedObfuscators.Any() 
                        ? string.Join(", ", artifacts.DetectedObfuscators) : "None", true)
                    .AddField("Stats", 
                        $"Size: {scriptCode.Length:N0}\n" +
                        $"Lines: {scriptCode.Split('\n').Length:N0}\n" +
                        $"Strings: {weAreDevs.Count}", true)
                    .AddField("URLs", urls.Count.ToString(), true);

                if (urls.Any())
                {
                    embed.AddField("Sample URLs", string.Join("\n", urls.Take(3)));
                }

                await ReplyAsync(embed: embed.Build());
            }
            catch (Exception ex)
            {
                await ReplyAsync($"❌ Error: {ex.Message}");
            }
        }

        [Command("urls")]
        [Summary("Extract URLs from a script")]
        public async Task UrlsAsync([Remainder] string code = null)
        {
            string scriptCode = code;

            if (Context.Message.Attachments.Count > 0)
            {
                var attachment = Context.Message.Attachments.First();
                using var http = new HttpClient();
                scriptCode = await http.GetStringAsync(attachment.Url);
            }

            if (string.IsNullOrWhiteSpace(scriptCode))
            {
                await ReplyAsync("❌ Please provide code or attach a file.");
                return;
            }

            var urls = new List<string>();

            // From WeAreDevs
            var weAreDevs = WeAreDevsDecoder.ExtractEncodedStrings(scriptCode);
            foreach (var str in WeAreDevsDecoder.DecodeAllStrings(weAreDevs))
                urls.AddRange(str.DetectedUrls);

            // Direct extraction
            var matches = Regex.Matches(scriptCode, @"https?://[^\s""'<>]+");
            foreach (Match m in matches)
                if (!urls.Contains(m.Value)) urls.Add(m.Value);

            // Discord invites
            var discord = Regex.Matches(scriptCode, @"discord\.gg/[a-zA-Z0-9]+");
            foreach (Match m in discord)
            {
                string url = "https://" + m.Value;
                if (!urls.Contains(url)) urls.Add(url);
            }

            if (!urls.Any())
            {
                await ReplyAsync("❌ No URLs found.");
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine($"🌐 **Found {urls.Count} URLs**\n```");
            
            foreach (var url in urls.Take(15))
                sb.AppendLine(url);
            
            if (urls.Count > 15)
                sb.AppendLine($"... and {urls.Count - 15} more");
            
            sb.AppendLine("```");

            if (urls.Count > 15)
            {
                using var ms = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", urls)));
                await Context.Channel.SendFileAsync(ms, "urls.txt", sb.ToString());
            }
            else
            {
                await ReplyAsync(sb.ToString());
            }
        }

        [Command("help")]
        [Summary("Show help")]
        public async Task HelpAsync()
        {
            var embed = new EmbedBuilder()
                .WithTitle("🤖 Ultimate Deobfuscator Bot")
                .WithDescription("Deobfuscates IronBrew, WeAreDevs, and MoonSec Lua scripts")
                .WithColor(Color.Green)
                .AddField("Commands", 
                    "`!deobf <code>` - Deobfuscate script\n" +
                    "`!analyze <code>` - Analyze script\n" +
                    "`!urls <code>` - Extract URLs\n" +
                    "`!help` - Show this help")
                .AddField("Usage",
                    "• Send code in message\n" +
                    "• Or attach .lua/.txt file\n" +
                    "• 30s cooldown\n" +
                    "• Max 500KB")
                .WithFooter("v7.0")
                .WithCurrentTimestamp();

            await ReplyAsync(embed: embed.Build());
        }
    }
}

using Ctrack.Banking;
using Ctrack.PluginKit;

// The bank plugin on the server: holds people's keys, sealed. Without its own key, a file that only this container gets, it doesn't start.
await PluginHost.RunAsync(args, (config, log) =>
{
    var vault = new Vault(config["Storage:Folder"] ?? "/data/plugin", Vault.ReadKey(config["Storage:KeyFile"] ?? "/run/secrets/plugin_bank_key"));
    return new BankPlugin(vault, new EnableBanking(EnableBanking.Way(), TimeProvider.System, log), TimeProvider.System, ask => ask.Storage);
});

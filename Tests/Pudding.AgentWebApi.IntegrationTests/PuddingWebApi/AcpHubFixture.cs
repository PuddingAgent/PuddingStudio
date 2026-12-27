namespace PuddingWebApiTests;

internal static class AcpHubFixture
{
    // Real agy discovers MCP tools during session/new or session/load, before session/prompt.
    internal const string Discovery = """
        function discoverHub([mount]) {
          if (!mount) return;
          const result = require('node:child_process').execFileSync(mount.command, mount.args, {
            windowsHide: true, timeout: 5000, encoding: 'utf8',
            env: { ...process.env, ...Object.fromEntries(mount.env.map(e => [e.name, e.value])) },
            input: JSON.stringify({ jsonrpc:'2.0', method:'tools/list', id:1 }) + '\n'
          });
          if (!JSON.parse(result).result.tools.length) throw Error('missing hub tools');
        }
        """ + "\n";
}

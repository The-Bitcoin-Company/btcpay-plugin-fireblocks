// Private process protocol, not an HTTP endpoint. Never print SDK errors or
// allow SDK console output to reach the reply stream (including during import).
const reply = process.stdout.write.bind(process.stdout);
process.stdout.write = () => true;
process.stderr.write = () => true;

try {
  const { DynamicSvmWalletClient } = await import('@dynamic-labs-wallet/node-svm');
  const { Ed25519KeygenResult } = await import('@dynamic-labs-wallet/node');
  const { createWallet, proveWallet } = await import('./wallet.mjs');
  if (Number(process.versions.node.split('.')[0]) !== 24 || typeof Ed25519KeygenResult !== 'function') {
    throw new Error('Unsupported runtime');
  }
  const chunks = [];
  let length = 0;
  for await (const chunk of process.stdin) {
    length += chunk.length;
    if (length > 256 * 1024) throw new Error('Request too large');
    chunks.push(chunk);
  }
  const { operation, environmentId, token, wallet } = JSON.parse(Buffer.concat(chunks).toString('utf8'));
  const client = new DynamicSvmWalletClient({
    environmentId: operation === 'probe' ? '00000000-0000-4000-8000-000000000001' : environmentId,
    debug: false,
    errorLogging: false
  });
  let result;
  if (operation === 'probe') {
    if (typeof client.signMessage !== 'function' || typeof client.fetchWalletMetadata !== 'function') throw new Error('SDK unavailable');
    result = true;
  } else {
    if ((operation !== 'create' && operation !== 'prove') ||
      !/^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/.test(environmentId) || typeof token !== 'string' || !token) {
      throw new Error('Invalid request');
    }
    await client.authenticateApiToken(token);
    result = operation === 'create' ? await createWallet(client, environmentId) :
      await proveWallet(client, environmentId, wallet, (pubkey, share) => new Ed25519KeygenResult(pubkey, share));
  }
  // Flush only this protocol reply. Each invocation has a fresh SDK session.
  reply(JSON.stringify(result), () => process.exit(0));
} catch {
  process.exitCode = 1;
  process.exit(1);
}

// Private process protocol, not an HTTP endpoint. Never print SDK errors or
// allow SDK console output to reach the reply stream (including during import).
const reply = process.stdout.write.bind(process.stdout);
process.stdout.write = () => true;
process.stderr.write = () => true;

try {
  const { DynamicSvmWalletClient } = await import('@dynamic-labs-wallet/node-svm');
  const { Ed25519KeygenResult } = await import('@dynamic-labs-wallet/node');
  const { runWalletOperation } = await import('./wallet.mjs');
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
  const command = JSON.parse(Buffer.concat(chunks).toString('utf8'));
  const { operation, environmentId, token, wallet } = command;
  const client = new DynamicSvmWalletClient({
    environmentId: ['probe', 'sweepQuote', 'sweepTrack'].includes(operation) ? '00000000-0000-4000-8000-000000000001' : environmentId,
    debug: false,
    errorLogging: false
  });
  let result;
  if (operation === 'probe') {
    if (typeof client.signMessage !== 'function' || typeof client.fetchWalletMetadata !== 'function') throw new Error('SDK unavailable');
    result = true;
  } else if (['sweepQuote', 'sweepSign', 'sweepTrack'].includes(operation)) {
    const { MAINNET, connectionFor, prepareSweep, signSweep, reconcileSweep } = await import('./sweep.mjs');
    const connection = connectionFor(MAINNET);
    try {
      if (operation === 'sweepTrack') result = await reconcileSweep(connection, MAINNET, command.signed);
      else if (operation === 'sweepQuote') result = (await prepareSweep(connection, MAINNET, command.source, command.recipient, command.amount)).quote;
      else {
        const proof = await runWalletOperation(client, { operation: 'prove', environmentId, token, wallet },
          (pubkey, share) => new Ed25519KeygenResult(pubkey, share));
        if (proof !== true) result = proof;
        else {
          if (wallet.walletMetadata.accountAddress !== command.source) throw new Error('WALLET_IDENTITY');
          const shares = wallet.externalServerKeyShares.map(({ pubkey, secretShare }) =>
            new Ed25519KeygenResult(Uint8Array.from(Buffer.from(pubkey, 'base64')), secretShare));
          result = await signSweep(connection, MAINNET, command, transaction => client.signTransaction({
            walletMetadata: wallet.walletMetadata, externalServerKeyShares: shares, transaction, chainId: '101', sponsor: false
          }));
        }
      }
    } catch (error) {
      result = { error: ['SWEEP_RECIPIENT', 'SWEEP_FUNDS'].includes(error?.message) ? error.message : 'WALLET_SIGNER' };
    }
  } else {
    if ((operation !== 'create' && operation !== 'prove') ||
      !/^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/.test(environmentId) || typeof token !== 'string' || !token) {
      throw new Error('Invalid request');
    }
    result = await runWalletOperation(client, { operation, environmentId, token, wallet },
      (pubkey, share) => new Ed25519KeygenResult(pubkey, share));
  }
  // A complete reply, including a recognized stage failure, exits normally.
  // Unexpected failures exit nonzero without a protocol reply or raw details.
  reply(JSON.stringify(result), () => process.exit(0));
} catch {
  process.exitCode = 1;
  process.exit(1);
}

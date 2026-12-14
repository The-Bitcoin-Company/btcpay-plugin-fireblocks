// Test-only subprocess for the disposable wallet UI exercise. No SDK, real
// credentials, blockchain key, or network access. Never install on a real host.
import assert from 'node:assert/strict';

const input = [];
for await (const chunk of process.stdin) input.push(chunk);
const { operation, environmentId, token, wallet } = JSON.parse(Buffer.concat(input));
assert.equal(process.argv.length, 2);
assert.equal(process.env.HOME, undefined);
assert.equal(environmentId, '00000000-0000-4000-8000-000000000001');
const nominalToken = 'fixture-wallet-token-not-a-credential';
const mockWallet = {
  environmentId,
  walletMetadata: {
    accountAddress: '11111111111111111111111111111112', walletId: 'fixture-wallet',
    chainName: 'SVM', thresholdSignatureScheme: 'TWO_OF_TWO',
    externalServerKeySharesBackupInfo: { simulated: ['fixture-pointer'] }
  },
  externalServerKeyShares: [{ secretShare: 'fixture-only-not-a-real-share' }]
};
if (operation === 'create') {
  assert.equal(token, nominalToken);
  process.stdout.write(JSON.stringify(mockWallet));
} else {
  assert.equal(operation, 'prove');
  assert.deepEqual(wallet, mockWallet);
  const noisy = 'fixture-raw-wallet-output-do-not-leak';
  const code = typeof token === 'string' && token.startsWith('fixture-code-') ? token.slice('fixture-code-'.length) : null;
  if (token === nominalToken) {
    process.stdout.write('true');
  } else {
    process.stderr.write(noisy);
    if (code) process.stdout.write(JSON.stringify({ error: code }));
    else if (token === 'fixture-unexpected-exit') {
      process.stdout.write('{"error":"WALLET_SIGN"}');
      process.exitCode = 1;
    } else if (token === 'fixture-timeout') {
      // A hanging child exercises the caller's own deadline, not an SDK error.
      await new Promise(resolve => setTimeout(resolve, 120_000));
    } else if (token === 'fixture-malformed-reply') process.stdout.write(`{"error":"${noisy}`);
    else if (token === 'fixture-extra-field') process.stdout.write(JSON.stringify({ error: 'WALLET_SIGN', detail: noisy }));
    else if (token === 'fixture-false-proof') process.stdout.write('false');
    else throw new Error(noisy);
  }
}

// Test-only subprocess for the disposable wallet UI exercise. No SDK, real
// credentials, blockchain key, or network access. Never install on a real host.
import assert from 'node:assert/strict';

const input = [];
for await (const chunk of process.stdin) input.push(chunk);
const { operation, environmentId, token, wallet } = JSON.parse(Buffer.concat(input));
assert.equal(process.argv.length, 2);
assert.equal(process.env.HOME, undefined);
assert.equal(environmentId, '00000000-0000-4000-8000-000000000001');
assert.equal(token, 'fixture-wallet-token-not-a-credential');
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
  process.stdout.write(JSON.stringify(mockWallet));
} else {
  assert.equal(operation, 'prove');
  assert.deepEqual(wallet, mockWallet);
  process.stdout.write('true');
}

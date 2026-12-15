import assert from 'node:assert/strict';
import { generateKeyPairSync, sign } from 'node:crypto';
import { spawnSync } from 'node:child_process';
import test from 'node:test';
import bs58 from 'bs58';
import { createWallet, proveWallet, runWalletOperation } from './wallet.mjs';

const env = '00000000-0000-4000-8000-000000000001';
let pair, pubkey, address;
do {
  pair = generateKeyPairSync('ed25519');
  pubkey = Uint8Array.from(Buffer.from(pair.publicKey.export({ format: 'jwk' }).x, 'base64url'));
  address = bs58.encode(pubkey);
} while (address === address.toLowerCase() || address === address.toUpperCase());
const metadata = {
  walletId: 'fixture-wallet', accountAddress: address, chainName: 'SVM',
  thresholdSignatureScheme: 'TWO_OF_TWO', derivationPath: '{}', shareSetId: 'fixture-set',
  externalServerKeySharesBackupInfo: { backups: { external: ['fixture-pointer'] } }
};
const share = { pubkey, secretShare: 'fixture-only-not-a-real-share' };
const makeShare = (pubkey, secretShare) => ({ pubkey, secretShare });

async function create() {
  return createWallet({
    createWalletAccount(options) {
      assert.deepEqual(options, { thresholdSignatureScheme: 'TWO_OF_TWO', backUpToDynamic: false });
      return { walletMetadata: metadata, externalServerKeyShares: [share], encryptedWalletApiKey: 'not-exported' };
    }
  }, env);
}

const messages = [];
const signer = {
  fetchWalletMetadata(address) {
    assert.equal(address, metadata.accountAddress);
    const { externalServerKeySharesBackupInfo, ...identity } = metadata;
    return identity;
  },
  signMessage(args) {
    assert.deepEqual(args.walletMetadata, metadata);
    assert.deepEqual(args.externalServerKeyShares, [share]);
    assert.equal(args.message[0], 255);
    messages.push(args.message);
    return bs58.encode(sign(null, args.message, pair.privateKey));
  }
};

test('loads the locked SDK/native binding in a fresh process without contacting Dynamic', () => {
  const result = spawnSync(process.execPath, ['--tls-min-v1.3', 'signer.mjs'], {
    cwd: new URL('.', import.meta.url), input: '{"operation":"probe"}', encoding: 'utf8', timeout: 10000
  });
  assert.equal(result.status, 0);
  assert.equal(result.stdout, 'true');
  assert.equal(result.stderr, '');
});

test('round-trips full metadata and binary shares; proves fresh off-chain Ed25519 control locally', async () => {
  const wire = JSON.stringify(await create());
  assert.ok(!wire.includes('not-exported'));
  assert.equal(await proveWallet(signer, env, JSON.parse(wire), makeShare), true);
  assert.equal(await proveWallet(signer, env, JSON.parse(wire), makeShare), true);
  assert.notDeepEqual(messages[0], messages[1]);
});

test('rejects wrong environment, mismatched remote identity and invalid, replayed or foreign signatures', async () => {
  const wallet = await create();
  const identityFailure = { error: 'WALLET_IDENTITY' };
  assert.deepEqual(await proveWallet(signer, `${env}0`, wallet, makeShare), identityFailure);
  for (const field of ['accountAddress', 'walletId', 'chainName', 'thresholdSignatureScheme', 'derivationPath', 'shareSetId']) {
    assert.deepEqual(await proveWallet({
      fetchWalletMetadata: () => ({ ...metadata, [field]: 'wrong' })
    }, env, wallet, makeShare), identityFailure);
  }
  assert.equal(await proveWallet(signer, env, wallet, makeShare), true);
  const replay = bs58.encode(sign(null, messages.at(-1), pair.privateKey));
  const foreign = generateKeyPairSync('ed25519');
  const signatures = [
    () => 'not-base58-0', () => bs58.encode(Buffer.alloc(32)), () => bs58.encode(Buffer.alloc(64)),
    () => replay,
    ({ message }) => bs58.encode(sign(null, message, foreign.privateKey))
  ];
  for (const signMessage of signatures) {
    assert.deepEqual(await proveWallet({ ...signer, signMessage }, env, wallet, makeShare), { error: 'WALLET_VERIFY' });
  }
});

test('lowercase lookup only admits an off-chain proof against the original backup key', async () => {
  const wallet = await create();
  const canonical = metadata.accountAddress;
  const remote = { ...metadata, chainName: 'SOL', accountAddress: canonical.toLowerCase() };
  const lookup = address => { assert.equal(address, canonical); return remote; };
  for (const result of [remote, { ...remote, chainName: 'SVM' }, { ...remote, accountAddress: canonical }]) {
    assert.equal(await proveWallet({ ...signer, fetchWalletMetadata: address => {
      assert.equal(address, canonical);
      return result;
    } }, env, wallet, makeShare), true);
  }
  assert.equal(wallet.walletMetadata.accountAddress, canonical);
  const foreign = generateKeyPairSync('ed25519');
  assert.deepEqual(await proveWallet({ fetchWalletMetadata: lookup, signMessage: ({ message }) =>
    bs58.encode(sign(null, message, foreign.privateKey)) }, env, wallet, makeShare), { error: 'WALLET_VERIFY' });
  const invalidLookups = [null, { ...remote, walletId: 'other' }, { ...remote, accountAddress: canonical + ' ' },
    { ...remote, accountAddress: canonical.toUpperCase() }, { ...remote, shareSetId: 'other' },
    { ...remote, chainName: null }, { ...remote, chainName: 'sol' }, { ...remote, chainName: 'EVM' },
    { ...remote, thresholdSignatureScheme: 'TWO_OF_THREE' }, { ...remote, derivationPath: null }];
  for (const invalid of invalidLookups) {
    assert.deepEqual(await proveWallet({ fetchWalletMetadata: () => invalid }, env, wallet, makeShare), { error: 'WALLET_IDENTITY' });
  }
});

test('attributes failures to the attempted stage, not provider error contents', async () => {
  const wallet = await create();
  const token = 'fixture-token-not-for-output';
  const request = { operation: 'prove', environmentId: env, token, wallet };
  const calls = [];
  const fail = async () => {
    throw Object.assign(new Error(`${token} ${share.secretShare}`), { code: 'WALLET_VERIFY', response: wallet });
  };
  const client = {
    authenticateApiToken: async () => { calls.push('auth'); },
    fetchWalletMetadata: async () => { calls.push('lookup'); return metadata; },
    signMessage: fail
  };
  assert.deepEqual(await runWalletOperation({ ...client, authenticateApiToken: fail }, request, makeShare), { error: 'WALLET_AUTH' });
  assert.deepEqual(calls, []);
  assert.deepEqual(await runWalletOperation({ ...client, fetchWalletMetadata: fail }, request, makeShare), { error: 'WALLET_LOOKUP' });
  assert.deepEqual(calls, ['auth']);
  assert.deepEqual(await runWalletOperation(client, request, () => { throw new Error(share.secretShare); }), { error: 'WALLET_SHARES' });
  assert.deepEqual(calls, ['auth', 'auth', 'lookup']);
  const malformed = { ...wallet, externalServerKeyShares: [{ pubkey: 'invalid', secretShare: share.secretShare }] };
  assert.deepEqual(await runWalletOperation(client, { ...request, wallet: malformed }, makeShare), { error: 'WALLET_SHARES' });
  assert.deepEqual(await runWalletOperation(client, request, makeShare), { error: 'WALLET_SIGN' });
});

test('unexpected helper input exits without echoing any input or error details', () => {
  const result = spawnSync(process.execPath, ['--tls-min-v1.3', 'signer.mjs'], {
    cwd: new URL('.', import.meta.url), encoding: 'utf8', timeout: 10000,
    input: JSON.stringify({ operation: 'unsupported', environmentId: env, token: 'fixture-secret' })
  });
  assert.equal(result.status, 1);
  assert.equal(result.stdout, '');
  assert.equal(result.stderr, '');
});

import assert from 'node:assert/strict';
import { generateKeyPairSync, sign } from 'node:crypto';
import { spawnSync } from 'node:child_process';
import test from 'node:test';
import bs58 from 'bs58';
import { createWallet, proveWallet } from './wallet.mjs';

const env = '00000000-0000-4000-8000-000000000001';
const pair = generateKeyPairSync('ed25519');
const pubkey = Uint8Array.from(Buffer.from(pair.publicKey.export({ format: 'jwk' }).x, 'base64url'));
const metadata = {
  walletId: 'fixture-wallet', accountAddress: bs58.encode(pubkey), chainName: 'SVM',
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
  assert.ok(await proveWallet(signer, env, JSON.parse(wire), makeShare));
  assert.ok(await proveWallet(signer, env, JSON.parse(wire), makeShare));
  assert.notDeepEqual(messages[0], messages[1]);
});

test('rejects wrong environment, mismatched remote identity and invalid, replayed or foreign signatures', async () => {
  const wallet = await create();
  await assert.rejects(proveWallet(signer, `${env}0`, wallet, makeShare));
  for (const field of ['walletId', 'accountAddress', 'chainName', 'thresholdSignatureScheme', 'derivationPath', 'shareSetId']) {
    await assert.rejects(proveWallet({
      fetchWalletMetadata: () => ({ ...metadata, [field]: 'wrong' })
    }, env, wallet, makeShare));
  }
  for (const signature of [Buffer.alloc(64), sign(null, messages[0], pair.privateKey)]) {
    await assert.rejects(proveWallet({ ...signer, signMessage: () => bs58.encode(signature) }, env, wallet, makeShare));
  }
});

import { createPublicKey, randomBytes, verify } from 'node:crypto';
import bs58 from 'bs58';

const scheme = 'TWO_OF_TWO';
const offChainDomain = Buffer.from('\xffsolana offchain\0BTCPay Fireblocks wallet activation v1\0', 'latin1');

function check(condition) {
  if (!condition) throw new Error('Invalid wallet data or signing proof');
}

function validateMetadata(metadata) {
  check(metadata?.chainName === 'SVM' && metadata.thresholdSignatureScheme === scheme &&
    typeof metadata.walletId === 'string' && metadata.walletId.length > 0 &&
    typeof metadata.externalServerKeySharesBackupInfo === 'object' && metadata.externalServerKeySharesBackupInfo !== null);
  check(bs58.decode(metadata.accountAddress).length === 32);
}

function encodeShare(share) {
  // SDK Ed25519KeygenResult holds a Uint8Array; JSON.stringify alone would
  // change its type to a numeric-key object and break native restore.
  check(share.pubkey instanceof Uint8Array && share.pubkey.length === 32 &&
    typeof share.secretShare === 'string' && share.secretShare.length > 0);
  return { pubkey: Buffer.from(share.pubkey).toString('base64'), secretShare: share.secretShare };
}

export async function createWallet(client, environmentId) {
  const { walletMetadata, externalServerKeyShares } = await client.createWalletAccount({
    thresholdSignatureScheme: scheme,
    backUpToDynamic: false
  });
  validateMetadata(walletMetadata);
  check(Array.isArray(externalServerKeyShares) && externalServerKeyShares.length > 0);
  return { environmentId, walletMetadata, externalServerKeyShares: externalServerKeyShares.map(encodeShare) };
}

export async function proveWallet(client, environmentId, wallet, shareFactory) {
  check(wallet.environmentId === environmentId);
  const { walletMetadata, externalServerKeyShares } = wallet;
  validateMetadata(walletMetadata);
  check(Array.isArray(externalServerKeyShares) && externalServerKeyShares.length > 0);
  const shares = externalServerKeyShares.map(({ pubkey, secretShare }) => {
    const bytes = Buffer.from(pubkey, 'base64');
    check(bytes.length === 32 && bytes.toString('base64') === pubkey &&
      typeof secretShare === 'string' && secretShare.length > 0);
    return shareFactory(Uint8Array.from(bytes), secretShare);
  });
  // The token authenticated the explicitly selected environment. Resolve the
  // address there, but do not replace the original full metadata with the lookup.
  const remote = await client.fetchWalletMetadata(walletMetadata.accountAddress);
  for (const field of ['walletId', 'accountAddress', 'chainName', 'thresholdSignatureScheme', 'derivationPath']) {
    check(remote[field] === walletMetadata[field]);
  }
  if (remote.shareSetId != null) check(remote.shareSetId === walletMetadata.shareSetId);

  // The start byte cannot be a valid Solana transaction message header. There
  // is no operator-provided message, transaction, RPC or broadcast operation.
  const message = Buffer.concat([offChainDomain, randomBytes(32)]);
  const signature = bs58.decode(await client.signMessage({ message, walletMetadata, externalServerKeyShares: shares }));
  const publicKey = createPublicKey({
    key: { kty: 'OKP', crv: 'Ed25519', x: Buffer.from(bs58.decode(walletMetadata.accountAddress)).toString('base64url') },
    format: 'jwk'
  });
  check(signature.length === 64 && verify(null, message, publicKey, signature));
  return true;
}

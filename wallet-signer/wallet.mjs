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

export async function runWalletOperation(client, { operation, environmentId, token, wallet }, shareFactory) {
  if (operation !== 'create' && operation !== 'prove') throw new Error('Invalid operation');
  try { await client.authenticateApiToken(token); }
  catch { return { error: 'WALLET_AUTH' }; }
  return operation === 'create' ? createWallet(client, environmentId) : proveWallet(client, environmentId, wallet, shareFactory);
}

export async function proveWallet(client, environmentId, wallet, shareFactory) {
  // Codes describe our operations, never an exception or claim about why the
  // SDK/provider failed. Even a provider error with its own code is discarded.
  const { walletMetadata, externalServerKeyShares } = wallet ?? {};
  let canonicalAddress;
  try {
    check(wallet?.environmentId === environmentId);
    validateMetadata(walletMetadata);
    canonicalAddress = walletMetadata.accountAddress;
    check(bs58.encode(bs58.decode(canonicalAddress)) === canonicalAddress);
  } catch { return { error: 'IDENTITY_MASK_64' }; }

  // The token authenticated the explicitly selected environment. Resolve the
  // address there, but do not replace the original full metadata with the lookup.
  let remote;
  try { remote = await client.fetchWalletMetadata(canonicalAddress); }
  catch { return { error: 'WALLET_LOOKUP' }; }
  try {
    // Dynamic's SVM lookup can return the exact address lowercased. This is only
    // a lookup hint: a fresh proof against the original backup key is mandatory.
    let mismatch = remote.accountAddress === canonicalAddress || remote.accountAddress === canonicalAddress.toLowerCase() ? 0 : 1;
    for (const [field, bit] of [['walletId', 2], ['chainName', 4], ['thresholdSignatureScheme', 8], ['derivationPath', 16]]) {
      // The Solana SDK creates SVM metadata; the lookup API documents SOL.
      // Do not normalize other chains or replace the metadata used for signing.
      if (field === 'chainName' && walletMetadata.chainName === 'SVM' && remote.chainName === 'SOL') continue;
      if (remote[field] !== walletMetadata[field]) mismatch |= bit;
    }
    if (remote.shareSetId != null && remote.shareSetId !== walletMetadata.shareSetId) mismatch |= 32;
    if (mismatch) return { error: `IDENTITY_MASK_${mismatch}` };
  } catch { return { error: 'IDENTITY_MASK_128' }; }

  let shares;
  try {
    check(Array.isArray(externalServerKeyShares) && externalServerKeyShares.length > 0);
    shares = externalServerKeyShares.map(({ pubkey, secretShare }) => {
      const bytes = Buffer.from(pubkey, 'base64');
      check(bytes.length === 32 && bytes.toString('base64') === pubkey &&
        typeof secretShare === 'string' && secretShare.length > 0);
      return shareFactory(Uint8Array.from(bytes), secretShare);
    });
  } catch { return { error: 'WALLET_SHARES' }; }

  // The start byte cannot be a valid Solana transaction message header. There
  // is no operator-provided message, transaction, RPC or broadcast operation.
  const message = Buffer.concat([offChainDomain, randomBytes(32)]);
  let serializedSignature;
  try { serializedSignature = await client.signMessage({ message, walletMetadata, externalServerKeyShares: shares }); }
  catch { return { error: 'WALLET_SIGN' }; }
  try {
    const signature = bs58.decode(serializedSignature);
    const publicKey = createPublicKey({
      key: { kty: 'OKP', crv: 'Ed25519', x: Buffer.from(bs58.decode(canonicalAddress)).toString('base64url') },
      format: 'jwk'
    });
    check(signature.length === 64 && verify(null, message, publicKey, signature));
  } catch { return { error: 'WALLET_VERIFY' }; }
  return true;
}

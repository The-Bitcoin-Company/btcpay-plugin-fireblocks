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

// Diagnostic only. Do not normalize the signed identity or use this result to authorize.
function addressMismatch(original, returned) {
  const expected = Buffer.from(bs58.decode(original)); // already validated
  const candidates = [];
  if (typeof returned === 'string' && returned.length <= 66) {
    try {
      const bytes = bs58.decode(returned);
      if (bytes.length === 32 && bs58.encode(bytes) === returned) candidates.push(Buffer.from(bytes));
    } catch { /* not base58 */ }
    if (/^(?:0x)?[0-9a-f]{64}$/i.test(returned)) candidates.push(Buffer.from(returned.replace(/^0x/i, ''), 'hex'));
    for (const encoding of ['base64', 'base64url']) {
      const bytes = Buffer.from(returned, encoding);
      const canonical = bytes.toString(encoding).replace(/=+$/, '');
      if (bytes.length === 32 && (returned === canonical || returned === canonical + '=')) candidates.push(bytes);
    }
  }
  if (!candidates.length) return 'unrecognizedFormat';
  const matches = candidates.filter(bytes => bytes.equals(expected)).length;
  return !matches ? 'differentKey' : matches === candidates.length ? 'sameKey' : 'ambiguousEncoding';
}

export async function proveWallet(client, environmentId, wallet, shareFactory) {
  // Codes describe our operations, never an exception or claim about why the
  // SDK/provider failed. Even a provider error with its own code is discarded.
  const { walletMetadata, externalServerKeyShares } = wallet ?? {};
  if (wallet?.environmentId !== environmentId) return { error: 'IDENTITY_LOCAL_ENVIRONMENT' };
  try { validateMetadata(walletMetadata); }
  catch { return { error: 'IDENTITY_LOCAL_METADATA' }; }

  // The token authenticated the explicitly selected environment. Resolve the
  // address there, but do not replace the original full metadata with the lookup.
  let remote;
  try { remote = await client.fetchWalletMetadata(walletMetadata.accountAddress); }
  catch { return { error: 'WALLET_LOOKUP' }; }
  if (!remote || typeof remote !== 'object') return { error: 'IDENTITY_REMOTE_METADATA' };
  for (const field of ['walletId', 'accountAddress', 'chainName', 'thresholdSignatureScheme', 'derivationPath', 'shareSetId']) {
    if (field === 'shareSetId' && remote[field] == null) continue; // Optional in older API responses.
    if (remote[field] !== walletMetadata[field]) {
      const reason = remote[field] == null ? 'remoteMissing' : walletMetadata[field] == null ? 'backupMissing' : 'different';
      if (field === 'accountAddress' && reason === 'different')
        return { error: `IDENTITY_accountAddress_${addressMismatch(walletMetadata[field], remote[field])}` };
      return { error: `IDENTITY_${field}_${reason}` };
    }
  }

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
      key: { kty: 'OKP', crv: 'Ed25519', x: Buffer.from(bs58.decode(walletMetadata.accountAddress)).toString('base64url') },
      format: 'jwk'
    });
    check(signature.length === 64 && verify(null, message, publicKey, signature));
  } catch { return { error: 'WALLET_VERIFY' }; }
  return true;
}

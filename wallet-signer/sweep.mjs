import { Connection, PublicKey, SystemProgram, Transaction, TransactionInstruction } from '@solana/web3.js';
import bs58 from 'bs58';

export const MAINNET = Object.freeze({
  rpc: 'https://api.mainnet-beta.solana.com', genesis: '5eykt4UsFv8P8NJdTREpY1vzqKqZKvdpKuc147dw2N9d',
  mint: 'EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v'
});
const token = new PublicKey('TokenkegQfeZyiNwAJbNbGKPFXCWuBvf9Ss623VQ5DA');
const associated = new PublicKey('ATokenGPvbdGVxr1b2hvZbsiqW5xWH25efTNsLJA8knL');
export const connectionFor = policy => new Connection(policy.rpc, { commitment: 'finalized', disableRetryOnRateLimit: true });
const ata = (owner, mint) => PublicKey.findProgramAddressSync([owner.toBuffer(), token.toBuffer(), mint.toBuffer()], associated)[0];
function require(condition, code = 'SWEEP_RECIPIENT') { if (!condition) throw new Error(code); }
function integer(text) { require(typeof text === 'string' && /^[1-9][0-9]{0,15}$/.test(text), 'SWEEP_FUNDS'); const n = BigInt(text); require(n <= BigInt(Number.MAX_SAFE_INTEGER), 'SWEEP_FUNDS'); return n; }

export async function assertCluster(connection, policy) {
  require(await connection.getGenesisHash() === policy.genesis, 'SWEEP_CLUSTER');
}
function account(info, mint, owner) {
  require(info && info.owner.equals(token) && info.data.length === 165 && !info.executable);
  require(new PublicKey(info.data.subarray(0, 32)).equals(mint) && new PublicKey(info.data.subarray(32, 64)).equals(owner));
  require(info.data[108] === 1); // initialized, not frozen
  // Delegated balances are excluded: this release transfers from the owner's ATA only.
  require(info.data.readUInt32LE(72) === 0);
  return info.data.readBigUInt64LE(64);
}

// Pure construction/read boundary, reusable by the disposable devnet harness.
// Production callers always pass MAINNET; no policy comes from process input.
export async function prepareSweep(connection, policy, source, recipient, amount) {
  await assertCluster(connection, policy);
  const from = new PublicKey(source), to = new PublicKey(recipient), mint = new PublicKey(policy.mint);
  require(from.toBase58() === source && to.toBase58() === recipient && !from.equals(to) && PublicKey.isOnCurve(to.toBytes()));
  const destination = await connection.getAccountInfo(to, 'finalized');
  require(!destination || (destination.owner.equals(SystemProgram.programId) && !destination.executable && destination.data.length === 0));
  const mintInfo = await connection.getAccountInfo(mint, 'finalized');
  require(mintInfo?.owner.equals(token) && mintInfo.data.length === 82 && mintInfo.data[44] === 6 && mintInfo.data[45] === 1);
  const sourceAta = ata(from, mint), recipientAta = ata(to, mint);
  const sourceInfo = await connection.getAccountInfo(sourceAta, 'finalized');
  const available = sourceInfo ? account(sourceInfo, mint, from) : 0n;
  const recipientInfo = await connection.getAccountInfo(recipientAta, 'finalized');
  if (recipientInfo) account(recipientInfo, mint, to);
  const rent = recipientInfo ? 0 : await connection.getMinimumBalanceForRentExemption(165, 'finalized');
  const lamports = await connection.getBalance(from, 'finalized');
  const latest = await connection.getLatestBlockhash('finalized');
  const transaction = new Transaction({ feePayer: from, blockhash: latest.blockhash, lastValidBlockHeight: latest.lastValidBlockHeight });
  // Create only when quoted as missing. If an existing ATA is closed after
  // signing, fail the transfer rather than charge unreviewed creation rent.
  // Idempotency handles another actor creating a missing ATA before execution.
  if (!recipientInfo) transaction.add(new TransactionInstruction({ programId: associated, data: Buffer.from([1]), keys: [
    { pubkey: from, isSigner: true, isWritable: true }, { pubkey: recipientAta, isSigner: false, isWritable: true },
    { pubkey: to, isSigner: false, isWritable: false }, { pubkey: mint, isSigner: false, isWritable: false },
    { pubkey: SystemProgram.programId, isSigner: false, isWritable: false }, { pubkey: token, isSigner: false, isWritable: false }
  ] }));
  const data = Buffer.alloc(10); data[0] = 12; data.writeBigUInt64LE(integer(amount), 1); data[9] = 6;
  transaction.add(new TransactionInstruction({ programId: token, data, keys: [
    { pubkey: sourceAta, isSigner: false, isWritable: true }, { pubkey: mint, isSigner: false, isWritable: false },
    { pubkey: recipientAta, isSigner: false, isWritable: true }, { pubkey: from, isSigner: true, isWritable: false }
  ] }));
  const fee = (await connection.getFeeForMessage(transaction.compileMessage(), 'finalized')).value;
  require(Number.isSafeInteger(fee) && fee > 0 && Number.isSafeInteger(rent) && Number.isSafeInteger(lamports), 'SWEEP_FUNDS');
  return { transaction, quote: { availableAtomic: available.toString(), solLamports: String(lamports), feeLamports: String(fee), rentLamports: String(rent) } };
}

export async function signSweep(connection, policy, command, sign) {
  const { transaction, quote } = await prepareSweep(connection, policy, command.source, command.recipient, command.amount);
  const cost = BigInt(quote.feeLamports) + BigInt(quote.rentLamports);
  require(BigInt(quote.availableAtomic) >= integer(command.amount) && BigInt(quote.solLamports) >= cost && cost <= BigInt(command.maxFee), 'SWEEP_FUNDS');
  // Simulate before signing with signature verification disabled; never send here.
  const simulation = await connection.simulateTransaction(transaction);
  require(simulation.value.err === null, 'SWEEP_FUNDS');
  const signature = await sign(transaction);
  require(typeof signature === 'string' && bs58.decode(signature).length === 64, 'WALLET_SIGN');
  transaction.addSignature(new PublicKey(command.source), Buffer.from(bs58.decode(signature)));
  require(transaction.verifySignatures(), 'WALLET_VERIFY');
  return { signature, transaction: transaction.serialize().toString('base64') };
}

export async function reconcileSweep(connection, policy, signed) {
  await assertCluster(connection, policy);
  const bytes = Buffer.from(signed.transaction, 'base64');
  const transaction = Transaction.from(bytes);
  require(transaction.verifySignatures() && bs58.encode(transaction.signature) === signed.signature, 'WALLET_VERIFY');
  const response = await connection.getSignatureStatuses([signed.signature], { searchTransactionHistory: true });
  const status = response.value[0];
  if (status?.confirmationStatus === 'finalized') return status.err === null ? 'Succeeded' : 'Failed';
  // Sending the same bytes is idempotent on Solana. Expired/unknown signatures
  // stay Pending rather than treating an RPC's absence as proof of nonpayment.
  if (!status) {
    const validity = await connection.isBlockhashValid(transaction.recentBlockhash, { commitment: 'finalized' });
    // Expiry prevents a future landing but does not prove a past payment was
    // absent from a pruned/history-incomplete RPC. Never unlock on null alone.
    if (!validity.value) return 'Pending';
    try {
      const returned = await connection.sendRawTransaction(bytes, { skipPreflight: false, preflightCommitment: 'finalized', maxRetries: 0 });
      require(returned === signed.signature, 'WALLET_VERIFY');
    } catch { /* uncertain transport/preflight; reconcile the original signature */ }
  }
  return 'Pending';
}

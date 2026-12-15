import { test } from 'node:test';
import assert from 'node:assert/strict';
import { Keypair, PublicKey, SystemProgram, Transaction } from '@solana/web3.js';
import bs58 from 'bs58';
import { MAINNET, prepareSweep, signSweep, reconcileSweep } from './sweep.mjs';

const source = Keypair.generate(), recipient = Keypair.generate().publicKey;
const token = new PublicKey('TokenkegQfeZyiNwAJbNbGKPFXCWuBvf9Ss623VQ5DA');
function fixture() {
  const data = Buffer.alloc(165); new PublicKey(MAINNET.mint).toBuffer().copy(data); source.publicKey.toBuffer().copy(data, 32);
  data.writeBigUInt64LE(2_000_000n, 64); data[108] = 1;
  const mint = Buffer.alloc(82); mint[44] = 6; mint[45] = 1;
  let calls = 0;
  return {
    genesis: MAINNET.genesis, sol: 10_000_000, available: data, calls: [], status: null, throws: false, recipientExists: false,
    async getGenesisHash() { return this.genesis; },
    async getAccountInfo(key) {
      if (key.equals(recipient)) return { owner: SystemProgram.programId, executable: false, data: Buffer.alloc(0) };
      if (key.toBase58() === MAINNET.mint) return { owner: token, data: mint };
      if (calls++ % 2 === 0) return { owner: token, data: this.available, executable: false };
      if (!this.recipientExists) return null;
      const received = Buffer.from(this.available); recipient.toBuffer().copy(received, 32);
      return { owner: token, data: received, executable: false };
    },
    async getMinimumBalanceForRentExemption() { return 2039280; },
    async getBalance() { return this.sol; },
    async getLatestBlockhash() { return { blockhash: Keypair.generate().publicKey.toBase58(), lastValidBlockHeight: 123 }; },
    async getFeeForMessage() { return { value: 5000 }; },
    async simulateTransaction() { return { value: { err: null } }; },
    async getSignatureStatuses() { return { value: [this.status] }; },
    async isBlockhashValid() { return { value: true }; },
    async sendRawTransaction(bytes) { this.calls.push(Buffer.from(bytes)); if (this.throws) throw new Error('lost response'); return bs58.encode(Transaction.from(bytes).signature); }
  };
}
const command = { source: source.publicKey.toBase58(), recipient: recipient.toBase58(), amount: '1000001', maxFee: '2044280' };
const sign = async tx => { tx.partialSign(source); return bs58.encode(tx.signature); };

test('fixed mainnet mint, transferChecked amount/decimals and rent-inclusive quote; sign never sends', async () => {
  const rpc = fixture();
  const prepared = await prepareSweep(rpc, MAINNET, command.source, command.recipient, command.amount);
  assert.deepEqual(prepared.quote, { availableAtomic: '2000000', solLamports: '10000000', feeLamports: '5000', rentLamports: '2039280' });
  const signed = await signSweep(rpc, MAINNET, command, sign);
  const tx = Transaction.from(Buffer.from(signed.transaction, 'base64'));
  assert.equal(tx.verifySignatures(), true); assert.equal(tx.instructions.length, 2);
  assert.equal(tx.instructions[0].data[0], 1); assert.equal(tx.instructions[1].data[0], 12);
  assert.equal(tx.instructions[1].data.readBigUInt64LE(1), 1000001n); assert.equal(tx.instructions[1].data[9], 6);
  assert.equal(tx.instructions[1].keys[1].pubkey.toBase58(), MAINNET.mint);
  assert.equal(rpc.calls.length, 0);
});

test('existing recipient ATA does not authorize creation rent if closed after signing', async () => {
  const rpc = fixture(); rpc.recipientExists = true;
  const signed = await signSweep(rpc, MAINNET, { ...command, maxFee: '5000' }, sign);
  const tx = Transaction.from(Buffer.from(signed.transaction, 'base64'));
  assert.equal(tx.instructions.length, 1);
  assert.equal(tx.instructions[0].data[0], 12); // transfer only; no create-account instruction
});

test('wrong cluster, off-curve recipient, insufficient USDC/SOL and changed fees fail before signing', async () => {
  let signed = 0; const noSign = () => { signed++; throw new Error('must not sign'); };
  const badCluster = fixture(); badCluster.genesis = 'devnet';
  await assert.rejects(signSweep(badCluster, MAINNET, command, noSign));
  const offCurve = PublicKey.findProgramAddressSync([Buffer.from('fixture')], token)[0].toBase58();
  await assert.rejects(signSweep(fixture(), MAINNET, { ...command, recipient: offCurve }, noSign));
  const lowUsdc = fixture(); lowUsdc.available.writeBigUInt64LE(0n, 64);
  await assert.rejects(signSweep(lowUsdc, MAINNET, command, noSign));
  const lowSol = fixture(); lowSol.sol = 5000;
  await assert.rejects(signSweep(lowSol, MAINNET, command, noSign));
  await assert.rejects(signSweep(fixture(), MAINNET, { ...command, maxFee: '5000' }, noSign));
  assert.equal(signed, 0);
});

test('lost response and restart replay only the same signature; only finalized status is terminal', async () => {
  const signed = await signSweep(fixture(), MAINNET, command, sign);
  const rpc = fixture(); rpc.throws = true;
  assert.equal(await reconcileSweep(rpc, MAINNET, signed), 'Pending');
  rpc.throws = false;
  assert.equal(await reconcileSweep(rpc, MAINNET, JSON.parse(JSON.stringify(signed))), 'Pending');
  assert.equal(rpc.calls.length, 2); assert.deepEqual(rpc.calls[0], rpc.calls[1]);
  // Expiry plus RPC absence is NOT proof that a payment never happened.
  rpc.isBlockhashValid = async () => ({ value: false });
  assert.equal(await reconcileSweep(rpc, MAINNET, signed), 'Pending');
  assert.equal(rpc.calls.length, 2); // expired bytes are no longer rebroadcast
  rpc.status = { confirmationStatus: 'confirmed', err: null };
  assert.equal(await reconcileSweep(rpc, MAINNET, signed), 'Pending');
  rpc.status = { confirmationStatus: 'finalized', err: null };
  assert.equal(await reconcileSweep(rpc, MAINNET, signed), 'Succeeded');
  rpc.status.err = { InstructionError: [1, 'fixture'] };
  assert.equal(await reconcileSweep(rpc, MAINNET, signed), 'Failed');
  assert.equal(rpc.calls.length, 2);
  await assert.rejects(reconcileSweep(rpc, MAINNET, { ...signed, signature: bs58.encode(Buffer.alloc(64)) }));
});

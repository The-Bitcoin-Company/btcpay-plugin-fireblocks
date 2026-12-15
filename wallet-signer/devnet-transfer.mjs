// Explicit integration exercise only; never imported by the production helper.
// Disposable in-memory keys and a newly minted valueless six-decimal test token.
import assert from 'node:assert/strict';
import { mkdtemp, open, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { Connection, Keypair, PublicKey, SystemProgram, Transaction, TransactionInstruction, sendAndConfirmTransaction } from '@solana/web3.js';
import bs58 from 'bs58';
import { signSweep, reconcileSweep } from './sweep.mjs';

if (process.argv.length !== 3 || process.argv[2] !== '--devnet-test-tokens-only') {
  console.error('Usage: node devnet-transfer.mjs --devnet-test-tokens-only'); process.exit(2);
}
const rpc = new Connection('https://api.devnet.solana.com', { commitment: 'finalized', disableRetryOnRateLimit: true });
const genesis = 'EtWTRABZaYq6iMfeYKouRu166VU2xqa1wcaWoxPkrZBG';
const payer = Keypair.generate(), recipient = Keypair.generate(), mint = Keypair.generate();
const token = new PublicKey('TokenkegQfeZyiNwAJbNbGKPFXCWuBvf9Ss623VQ5DA');
const associated = new PublicKey('ATokenGPvbdGVxr1b2hvZbsiqW5xWH25efTNsLJA8knL');
const ata = owner => PublicKey.findProgramAddressSync([owner.toBuffer(), token.toBuffer(), mint.publicKey.toBuffer()], associated)[0];
async function finalized(signature) {
  for (let attempt = 0; attempt < 90; attempt++) {
    const status = (await rpc.getSignatureStatuses([signature], { searchTransactionHistory: true })).value[0];
    if (status?.confirmationStatus === 'finalized') { assert.equal(status.err, null); return; }
    await new Promise(resolve => setTimeout(resolve, 1000));
  }
  throw new Error('Finality not observed');
}
let stage = 'cluster', directory;
try {
  assert.equal(await rpc.getGenesisHash(), genesis);
  stage = 'disposable-airdrop';
  const airdrop = await rpc.requestAirdrop(payer.publicKey, 50_000_000);
  await finalized(airdrop);
  stage = 'test-token-setup';
  const sourceAta = ata(payer.publicKey), recipientAta = ata(recipient.publicKey);
  const initialize = Buffer.alloc(67); initialize[0] = 20; initialize[1] = 6;
  payer.publicKey.toBuffer().copy(initialize, 2); initialize[34] = 0;
  const mintTo = Buffer.alloc(9); mintTo[0] = 7; mintTo.writeBigUInt64LE(2_000_000n, 1);
  const setup = new Transaction().add(
    SystemProgram.createAccount({ fromPubkey: payer.publicKey, newAccountPubkey: mint.publicKey, lamports: await rpc.getMinimumBalanceForRentExemption(82), space: 82, programId: token }),
    new TransactionInstruction({ programId: token, data: initialize, keys: [{ pubkey: mint.publicKey, isSigner: false, isWritable: true }] }),
    new TransactionInstruction({ programId: associated, data: Buffer.from([1]), keys: [
      { pubkey: payer.publicKey, isSigner: true, isWritable: true }, { pubkey: sourceAta, isSigner: false, isWritable: true },
      { pubkey: payer.publicKey, isSigner: false, isWritable: false }, { pubkey: mint.publicKey, isSigner: false, isWritable: false },
      { pubkey: SystemProgram.programId, isSigner: false, isWritable: false }, { pubkey: token, isSigner: false, isWritable: false }
    ] }),
    new TransactionInstruction({ programId: token, data: mintTo, keys: [
      { pubkey: mint.publicKey, isSigner: false, isWritable: true }, { pubkey: sourceAta, isSigner: false, isWritable: true },
      { pubkey: payer.publicKey, isSigner: true, isWritable: false }
    ] })
  );
  await sendAndConfirmTransaction(rpc, setup, [payer, mint], { commitment: 'finalized' });
  stage = 'sign-without-broadcast';
  const policy = { rpc: 'https://api.devnet.solana.com', genesis, mint: mint.publicKey.toBase58() };
  const signed = await signSweep(rpc, policy, { source: payer.publicKey.toBase58(), recipient: recipient.publicKey.toBase58(), amount: '1000001', maxFee: '3000000' }, async tx => {
    tx.partialSign(payer); return bs58.encode(tx.signature);
  });
  assert.equal((await rpc.getSignatureStatuses([signed.signature], { searchTransactionHistory: true })).value[0], null);
  stage = 'durable-original-identity';
  directory = await mkdtemp(join(tmpdir(), 'solana-sweep-devnet-'));
  const file = await open(join(directory, 'journal.json'), 'wx', 0o600);
  await file.writeFile(JSON.stringify(signed)); await file.sync(); await file.close();
  const restored = JSON.parse(await readFile(join(directory, 'journal.json'), 'utf8'));
  // Deliberately lose the first RPC reply after dispatch; replay from disk.
  stage = 'lost-response-replay';
  const lostReply = Object.create(rpc);
  lostReply.sendRawTransaction = async (...args) => { await rpc.sendRawTransaction(...args); throw new Error('simulated lost response'); };
  await reconcileSweep(lostReply, policy, signed);
  await reconcileSweep(rpc, policy, restored);
  await finalized(signed.signature);
  assert.equal(await reconcileSweep(rpc, policy, restored), 'Succeeded');
  stage = 'exactly-one-transfer';
  assert.equal((await rpc.getTokenAccountBalance(sourceAta, 'finalized')).value.amount, '999999');
  assert.equal((await rpc.getTokenAccountBalance(recipientAta, 'finalized')).value.amount, '1000001');
  const signatures = await rpc.getSignaturesForAddress(recipientAta, { limit: 10 }, 'finalized');
  assert.deepEqual(signatures.map(s => s.signature), [signed.signature]);
  console.log(JSON.stringify({ result: 'passed', cluster: 'Solana devnet', signer: 'disposable local Ed25519 (not Dynamic MPC)', mint: policy.mint,
    source: payer.publicKey.toBase58(), recipient: recipient.publicKey.toBase58(), signature: signed.signature,
    amountAtomic: '1000001', decimals: 6, finalized: true, transfers: 1, sameBytesReplay: true }));
} catch {
  console.log(JSON.stringify({ result: 'not-completed', cluster: 'Solana devnet', stage, transfersVerified: false }));
  process.exitCode = 1;
} finally { if (directory) await rm(directory, { recursive: true, force: true }); }

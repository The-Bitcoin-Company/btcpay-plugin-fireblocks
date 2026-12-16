#!/usr/bin/env python3
# pyright: basic
"""Exercise USD-denominated Base Sepolia recovery on an owned disposable host.

Uses a reconstructed report/schema fixture, not a captured tenant GET or funds.
Run through scripts/test-usd-settlement.sh only.
"""

import argparse
import base64
import copy
import hashlib
import hmac
import json
import subprocess
import threading
import time
import urllib.request
import uuid
from datetime import UTC, datetime, timedelta
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("fixture_root")
parser.add_argument("port", type=int)
args = parser.parse_args()
root = Path(args.fixture_root).resolve()
assert root.name.startswith("fb31-ui-") and (root / "owned-reset-ui-fixture").is_file()
base = f"http://127.0.0.1:{args.port}"
http = urllib.request.build_opener(urllib.request.ProxyHandler({}))
email = f"fixture-{uuid.uuid4().hex}@example.test"
password = f"Fixture-{uuid.uuid4().hex}!1aA"
basic = base64.b64encode(f"{email}:{password}".encode()).decode()
flows = {}
credentials = {"test-env": "fixture-test-token", "live-env": "fixture-live-token"}
secrets = {
    "test-env": "fixture-test-webhook-secret",
    "live-env": "fixture-live-webhook-secret",
}
fixture = json.loads(
    (
        Path(__file__).resolve().parents[1]
        / "tests/BTCPayServer.Plugins.Fireblocks.Tests/Fixtures/Dynamic/reported-base-sepolia-usd-shape.json"
    ).read_text()
)


def api(method, path, body=None, authenticate=True) -> Any:
    headers = {"Content-Type": "application/json"}
    if authenticate:
        headers["Authorization"] = "Basic " + basic
    request = urllib.request.Request(
        base + path,
        data=None if body is None else json.dumps(body).encode(),
        method=method,
        headers=headers,
    )
    with http.open(request, timeout=30) as response:
        content = response.read()
        return json.loads(content) if content else None


class Provider(BaseHTTPRequestHandler):
    def respond(self, value, code=200):
        data = json.dumps(value).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def authorized(self, environment):
        return self.headers.get("Authorization") == "Bearer " + credentials.get(
            environment, "unknown"
        )

    def do_POST(self):
        environment = self.path.split("/")[2]
        if self.path != f"/server/{environment}/payment-links" or not self.authorized(
            environment
        ):
            self.respond({}, 401)
            return
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        flow_id = "fixture-" + uuid.uuid4().hex
        wire = copy.deepcopy(fixture)
        wire.update(
            id=flow_id,
            amount=request["amount"],
            currency=request["currency"],
            memo=request["memo"],
            settlementConfig=request["settlementConfig"],
            destinationConfig=request["destinationConfig"],
        )
        wire["settlement"]["toAddress"] = request["destinationConfig"]["destinations"][
            0
        ]["identifier"]
        wire["settlementTxHash"] = "fixture-transaction-" + uuid.uuid4().hex
        wire["settlement"]["completedAt"] = datetime.now(UTC).isoformat()
        flows[flow_id] = {"environment": environment, "wire": wire, "ready": False}
        self.respond(
            {
                "flow": {
                    "id": flow_id,
                    "mode": "payment",
                    "expiresAt": (
                        datetime.now(UTC) + timedelta(minutes=15)
                    ).isoformat(),
                },
                "paymentUrl": f"{provider_url}/pay/{flow_id}",
            },
            201,
        )

    def do_GET(self):
        flow_id = self.path.rsplit("/", 1)[-1]
        flow = flows.get(flow_id)
        if (
            flow is None
            or self.path != f"/server/{flow['environment']}/flow/{flow_id}"
            or not self.authorized(flow["environment"])
        ):
            self.respond({}, 401)
            return
        wire = copy.deepcopy(flow["wire"])
        if not flow["ready"]:
            wire.update(executionState="initiated", settlementState="none")
            wire.pop("settlement", None)
            wire.pop("settlementTxHash", None)
        self.respond(wire)

    def log_message(self, *_args):
        pass


provider = ThreadingHTTPServer(("127.0.0.1", 0), Provider)
provider_url = f"http://127.0.0.1:{provider.server_port}"
threading.Thread(target=provider.serve_forever, daemon=True).start()


def sql(statement):
    return subprocess.check_output(
        [
            "psql",
            "-h",
            str(root),
            "-U",
            "fixture",
            "-d",
            "postgres",
            "-At",
            "-c",
            statement,
        ],
        text=True,
    ).strip()


def quoted(value):
    return "'" + value.replace("'", "''") + "'"


def store(testnet):
    result = api(
        "POST",
        "/api/v1/stores",
        {"name": "Test fixture" if testnet else "Live fixture"},
    )
    environment = "test-env" if testnet else "live-env"
    api(
        "PUT",
        f"/api/v1/stores/{result['id']}/payment-methods/FIREBLOCKS-FLOW",
        {
            "enabled": True,
            "config": {
                "useBaseSepoliaTestnet": testnet,
                "environmentId": environment,
                "apiEndpoint": provider_url,
                "apiCredential": credentials[environment],
                "webhookSecret": secrets[environment],
                "acceptedRiskStates": "cleared",
                "hostedPaymentBaseUrl": provider_url,
                "solanaDestinationAddress": "0x1111111111111111111111111111111111111111"
                if testnet
                else "11111111111111111111111111111111",
                "paymentExpiryMinutes": 15,
            },
        },
    )
    return result["id"]


def create_invoice(store_id):
    created = api(
        "POST",
        f"/api/v1/stores/{store_id}/invoices",
        {
            "amount": "2.00",
            "currency": "USD",
            "checkout": {"paymentMethods": ["FIREBLOCKS-FLOW"]},
        },
    )
    methods = api(
        "GET", f"/api/v1/stores/{store_id}/invoices/{created['id']}/payment-methods"
    )
    method = next(
        item for item in methods if item["paymentMethodId"] == "FIREBLOCKS-FLOW"
    )
    flow_id = method["additionalData"]["flowId"]
    assert flow_id in flows
    # Exercise the installed Razor checkout extension, not just JSON/model tests.
    with http.open(base + f"/i/{created['id']}/FIREBLOCKS-FLOW", timeout=30) as response:
        checkout = response.read().decode()
        assert response.status == 200
        assert 'id="PayWithFireblocksFlow"' in checkout
        assert "Open hosted Flow payment" in checkout
        assert "Base Sepolia (84532)" in checkout
    with http.open(base + "/Resources/fireblocks.svg", timeout=30) as response:
        assert response.status == 200 and "image/svg+xml" in response.headers["Content-Type"]
        assert b"<svg" in response.read()
    return created["id"], flow_id


def notify(store_id, flow_id, event_id):
    body = json.dumps(
        {
            "eventId": event_id,
            "eventName": "flow.settlement.updated",
            "environmentId": "test-env",
            "data": {
                "flowId": flow_id,
                "newState": "completed",
                "additionalData": {
                    "settledAmount": {"amount": "1", "amountUsd": "999999"}
                },
            },
        },
        separators=(",", ":"),
    ).encode()
    signature = hmac.new(secrets["test-env"].encode(), body, hashlib.sha256).hexdigest()
    request = urllib.request.Request(
        base + f"/stores/{store_id}/fireblocks/webhook",
        data=body,
        method="POST",
        headers={
            "Content-Type": "application/json",
            "x-dynamic-signature-256": "sha256=" + signature,
        },
    )
    with http.open(request, timeout=30) as response:
        assert response.status == 200


api(
    "POST",
    "/api/v1/users",
    {"email": email, "password": password, "isAdministrator": True},
    False,
)
test_store, live_store = store(True), store(False)
live_before = sql(
    f"""SELECT "DerivationStrategies"::text || "StoreBlob"::text FROM "Stores" WHERE "Id"={quoted(live_store)}"""
)
invoice_id, flow_id = create_invoice(test_store)
# Existing request remains USD/2.00. Only the server fixture becomes completed;
# no new attempt, source attachment, payer signature or funds are submitted.
flows[flow_id]["ready"] = True
notify(test_store, flow_id, "fixture-event-" + flow_id)
for _ in range(60):
    status = api("GET", f"/api/v1/stores/{test_store}/invoices/{invoice_id}")["status"]
    if status == "Settled":
        break
    time.sleep(0.5)
else:
    raise AssertionError("Fixture USD invoice did not become Settled")
notify(test_store, flow_id, "fixture-event-" + flow_id)
notify(test_store, flow_id, "fixture-repeated-" + flow_id)
assert (
    sql(
        f"""SELECT count(*) FROM "Payments" WHERE "InvoiceDataId"={quoted(invoice_id)}"""
    )
    == "1"
)
assert (
    sql(
        f"""SELECT count(*) FROM "Payments" WHERE "InvoiceDataId"={quoted(invoice_id)} AND "Currency"='USD' AND "Amount"=2.00"""
    )
    == "1"
)
assert (
    sql(
        f"""SELECT settlement_amount_atomic FROM "Fireblocks".fireblocks_payment_attempts WHERE invoice_id={quoted(invoice_id)}"""
    )
    == "2004137"
)
print(
    "PASS: reconstructed missing-metadata/USD-quote fixture: actual BTCPay payment insertion and invoice watcher changed the same invoice from New to Settled; exactly one USD 2.00 credit retained 2.004137 USDC evidence despite duplicate events and bogus webhook USD estimates."
)

for fault in ["underpayment", "symbol", "decimals", "network", "contract", "recipient"]:
    invoice_id, flow_id = create_invoice(test_store)
    wire = flows[flow_id]["wire"]
    if fault == "underpayment":
        wire["settlement"]["amount"] = "2004136"
    if fault == "symbol":
        wire["settlement"]["toTokenInfo"] = {"symbol": "USDT"}
    if fault == "decimals":
        wire["settlement"]["toTokenInfo"] = {"decimals": 18}
    if fault == "network":
        wire["settlement"]["toChainId"] = "8453"
    if fault == "contract":
        wire["settlement"]["toToken"] = "0x2222222222222222222222222222222222222222"
    if fault == "recipient":
        wire["settlement"]["toAddress"] = "0x2222222222222222222222222222222222222222"
    flows[flow_id]["ready"] = True
    notify(test_store, flow_id, "fixture-event-" + flow_id)
    assert (
        sql(
            f"""SELECT count(*) FROM "Payments" WHERE "InvoiceDataId"={quoted(invoice_id)}"""
        )
        == "0"
    )
    assert (
        sql(
            f"""SELECT count(*) FROM "Fireblocks".fireblocks_payment_attempts WHERE invoice_id={quoted(invoice_id)} AND settlement_transaction_id IS NULL AND state=1"""
        )
        == "1"
    )
    assert (
        api("GET", f"/api/v1/stores/{test_store}/invoices/{invoice_id}")["status"]
        == "New"
    )
print(
    "PASS: real host rejects one-atomic-unit underdelivery, contradictory symbol/decimals and wrong network/contract/recipient without reserving or crediting any invoice."
)
# An already-created, unreserved attempt rejected by the old guard must recover
# by the normal one-minute poll, without a new webhook, attempt or payment.
invoice_id, flow_id = create_invoice(test_store)
sql(
    f"""UPDATE "Fireblocks".fireblocks_payment_attempts SET error='Settlement profile mismatch: symbol (missing), decimals (missing).' WHERE invoice_id={quoted(invoice_id)}"""
)
flows[flow_id]["ready"] = True
deadline = time.monotonic() + 100
while time.monotonic() < deadline:
    if (
        api("GET", f"/api/v1/stores/{test_store}/invoices/{invoice_id}")["status"]
        == "Settled"
    ):
        break
    time.sleep(1)
else:
    raise AssertionError("Normal poll did not recover the existing fixture invoice")
assert (
    sql(
        f"""SELECT count(*) FROM "Payments" WHERE "InvoiceDataId"={quoted(invoice_id)}"""
    )
    == "1"
)
assert (
    sql(
        f"""SELECT count(*) FROM "Fireblocks".fireblocks_webhook_events WHERE flow_id={quoted(flow_id)}"""
    )
    == "0"
)
assert (
    sql(
        f"""SELECT count(*) FROM "Fireblocks".fireblocks_payment_attempts WHERE invoice_id={quoted(invoice_id)}"""
    )
    == "1"
)
assert (
    sql(
        f"""SELECT count(*) FROM "Payments" WHERE "InvoiceDataId"={quoted(invoice_id)} AND "Currency"='USD' AND "Amount"=2.00"""
    )
    == "1"
)
assert (
    sql(
        f"""SELECT settlement_amount_atomic FROM "Fireblocks".fireblocks_payment_attempts WHERE invoice_id={quoted(invoice_id)}"""
    )
    == "2004137"
)
print(
    "PASS: normal scheduled polling, without a webhook, recovered one existing unreserved USD attempt and settled its real host invoice exactly once; no replacement attempt or repayment."
)
assert live_before == sql(
    f"""SELECT "DerivationStrategies"::text || "StoreBlob"::text FROM "Stores" WHERE "Id"={quoted(live_store)}"""
)
assert api("GET", f"/api/v1/stores/{live_store}/payment-methods/FIREBLOCKS-FLOW")[
    "enabled"
]
provider.shutdown()
print(
    "PASS: coexisting mainnet configuration remains unchanged/enabled. Fixture-only loopback host/provider; not a captured authenticated staging GET, not a verified staging credit, and no real payment or repayment occurred."
)

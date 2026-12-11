#!/usr/bin/env python3
# pyright: basic
"""Exercise real cookie-authenticated reset forms in an owned disposable host.

Run through scripts/test-reset-ui.sh, not against an operator instance.
"""

import argparse
import base64
import json
import subprocess
import threading
import urllib.parse
import urllib.request
import uuid
from html.parser import HTMLParser
from http.cookiejar import CookieJar
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("fixture_root")
parser.add_argument("port", type=int)
args = parser.parse_args()
ROOT = str(Path(args.fixture_root).resolve())
assert (
    Path(ROOT).name.startswith("fb31-ui-")
    and Path(ROOT, "owned-reset-ui-fixture").is_file()
), "Use the owned disposable launcher"
BASE = f"http://127.0.0.1:{args.port}"
email = "fixture-" + uuid.uuid4().hex + "@example.test"
password = "FixtureOnly-" + uuid.uuid4().hex + "!1aA"
cookies = CookieJar()
http = urllib.request.build_opener(
    urllib.request.ProxyHandler({}), urllib.request.HTTPCookieProcessor(cookies)
)
basic = base64.b64encode(f"{email}:{password}".encode()).decode()
provider_flows = {}


class ProviderRead(BaseHTTPRequestHandler):
    def do_GET(self):
        flow_id = self.path.rsplit("/", 1)[-1]
        if (
            self.headers.get("Authorization") != "Bearer fixture-api-token"
            or self.path != f"/server/fixture-environment/flow/{flow_id}"
            or flow_id not in provider_flows
        ):
            self.send_error(404)
            return
        payload = json.dumps(provider_flows[flow_id]).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def log_message(self, *_args):
        pass


provider = ThreadingHTTPServer(("127.0.0.1", 0), ProviderRead)
provider_url = f"http://127.0.0.1:{provider.server_port}"
threading.Thread(target=provider.serve_forever, daemon=True).start()


def api(method, path, body=None, auth=True):
    headers = {"Content-Type": "application/json"}
    if auth:
        headers["Authorization"] = "Basic " + basic
    req = urllib.request.Request(
        BASE + path,
        data=json.dumps(body).encode() if body is not None else None,
        headers=headers,
        method=method,
    )
    with http.open(req) as r:
        return json.load(r)


class Forms(HTMLParser):
    def __init__(self, html):
        super().__init__()
        self.forms = []
        self.form = None
        self.feed(html)

    def handle_starttag(self, tag, attrs):
        a = dict(attrs)
        if tag == "form":
            self.form = {"action": a.get("action", ""), "fields": {}}
            self.forms.append(self.form)
        if tag == "input" and self.form is not None and a.get("name"):
            if a.get("type") in ["checkbox", "radio"] and "checked" not in a:
                return
            self.form["fields"].setdefault(a["name"], a.get("value", ""))

    def handle_endtag(self, tag):
        if tag == "form":
            self.form = None


def get(path):
    with http.open(BASE + path) as r:
        assert r.status == 200
        return r.read().decode()


def post(form, fields=None):
    data = dict(form["fields"])
    data.update(fields or {})
    url = urllib.parse.urljoin(BASE, form["action"])
    assert url.startswith(BASE + "/")
    with http.open(
        urllib.request.Request(
            url, data=urllib.parse.urlencode(data).encode(), method="POST"
        )
    ) as r:
        return r.read().decode(), r.url


def form(html, suffix):
    return next(f for f in Forms(html).forms if f["action"].endswith(suffix))


def sql(statement):
    return subprocess.check_output(
        ["psql", "-h", ROOT, "-U", "fixture", "-d", "postgres", "-At", "-c", statement],
        text=True,
    ).strip()


def configure(store):
    path = f"/stores/{store}/fireblocks"
    page = get(path)
    f = form(page, "/fireblocks")
    page, _url = post(
        f,
        {
            "Enabled": "true",
            "UseBaseSepoliaTestnet": "false",
            "EnvironmentId": "fixture-environment",
            "ApiEndpoint": provider_url,
            "ApiCredential": "fixture-api-token",
            "WebhookSecret": "fixture-webhook-secret",
            "AcceptedRiskStates": "cleared",
            "HostedPaymentBaseUrl": provider_url,
            "SolanaDestinationAddress": "11111111111111111111111111111111",
            "PaymentExpiryMinutes": "15",
        },
    )
    assert "Fireblocks Flow settings saved." in page
    return get(path)


api(
    "POST",
    "/api/v1/users",
    {"email": email, "password": password, "isAdministrator": True},
    False,
)
login = get("/login")
page, url = post(
    Forms(login).forms[0], {"Email": email, "Password": password, "Method": "Password"}
)
assert "/login" not in urllib.parse.urlsplit(url).path, "Cookie authentication failed"
a = api("POST", "/api/v1/stores", {"name": "Reset UI A"})["id"]
b = api("POST", "/api/v1/stores", {"name": "Reset UI B"})["id"]
configure(a)
configure(b)
# Fixture-only expired invoice, seeded in the isolated database. No blockchain
# backend, hosted link or payer transaction is activated by this exercise.
invoice = uuid.uuid4().hex
q = lambda value: "'" + value.replace("'", "''") + "'"
sql(
    f"""INSERT INTO "Invoices" ("Id","StoreDataId","Status","Blob2","Created","Currency","Amount","Archived") VALUES ({q(invoice)},{q(b)},'Expired',jsonb_build_object('expirationTime',floor(extract(epoch from now()-interval '2 hours')),'currency','USD','price',1),now()-interval '3 hours','USD',1,false)"""
)
attempt = uuid.uuid4().hex
sql(
    f"""INSERT INTO "Fireblocks".fireblocks_payment_attempts (id,store_id,invoice_id,attempt_number,created_at,expires_at,api_endpoint,environment_id,requested_usd,creation_request,state) VALUES ({q(attempt)},{q(b)},{q(invoice)},1,now()-interval '3 hours',now()-interval '2 hours',{q(provider_url)},'fixture-environment',1,'{{}}',2)"""
)
b_before = sql(
    f"""SELECT "DerivationStrategies"::text || "StoreBlob"::text FROM "Stores" WHERE "Id"={q(b)}"""
)
assert (
    sql(
        f"""SELECT count(*) FROM "Fireblocks".fireblocks_payment_attempts WHERE store_id={q(a)}"""
    )
    == "0"
)
page = get(f"/stores/{a}/fireblocks")
reset = form(page, "/reset-network")
assert reset["fields"]["useBaseSepoliaTestnet"] == "true"
# No confirmation must not change this store.
denied, url = post(reset, {"confirmed": "false"})
assert "Confirm loss of local signing access" in denied
assert "Selected LIVE MODE" in denied
# Real cookie-authenticated form, antiforgery token and generated action URL.
page, url = post(form(denied, "/reset-network"), {"confirmed": "true"})
assert "Fireblocks setup reset." in page
reloaded = get(f"/stores/{a}/fireblocks")
f = form(reloaded, "/fireblocks")["fields"]
assert f["UseBaseSepoliaTestnet"] == "true" and f["Enabled"] == "false"
assert f["EnvironmentId"] == "" and f["SolanaDestinationAddress"] == ""
assert f["ApiCredential"] == "" and f["WebhookSecret"] == ""
assert b_before == sql(
    f"""SELECT "DerivationStrategies"::text || "StoreBlob"::text FROM "Stores" WHERE "Id"={q(b)}"""
)
assert (
    sql(
        f"""SELECT state FROM "Fireblocks".fireblocks_payment_attempts WHERE id={q(attempt)}"""
    )
    == "2"
)
print(
    "PASS: authenticated settings UI: A live configured, zero attempts; B expired unresolved attempt; unconfirmed A reset denied; confirmed A reset persists blank Base Sepolia with checkout disabled after reload; B unchanged."
)
# The unresolved store's actual page must expose its blockers and explicit override.
page = get(f"/stores/{b}/fireblocks")
assert invoice in page and "Uncertain" in page and "Reset anyway" in page
force = next(f for f in Forms(page).forms if f["fields"].get("resetAnyway") == "true")
page, url = post(force, {"confirmed": "true", "acceptManualAccounting": "false"})
assert "unresolved Flow attempts" in page
assert (
    sql(
        f"""SELECT state FROM "Fireblocks".fireblocks_payment_attempts WHERE id={q(attempt)}"""
    )
    == "2"
)
force = next(f for f in Forms(page).forms if f["fields"].get("resetAnyway") == "true")
page, url = post(force, {"confirmed": "true", "acceptManualAccounting": "true"})
assert "Fireblocks setup reset." in page
assert (
    sql(
        f"""SELECT state FROM "Fireblocks".fireblocks_payment_attempts WHERE id={q(attempt)}"""
    )
    == "6"
)
assert sql(f"""SELECT "Status" FROM "Invoices" WHERE "Id"={q(invoice)}""") == "Expired"
print(
    "PASS: authenticated settings UI: expired unresolved B attempt listed with evidence/grace guidance; separately acknowledged Reset anyway keeps attempt manual/unresolved and invoice Expired, erases setup, persists Base Sepolia with checkout disabled."
)
# Exercise the ordinary-reset provider read under the real exclusive MVC lease.
for execution, settlement, source_tx, expected_state in [
    ("expired", "none", None, "5"),
    ("source_confirmed", "settling", "fixture-source-tx", "6"),
]:
    store = api("POST", "/api/v1/stores", {"name": "Reset UI provider fixture"})["id"]
    configure(store)
    invoice_id, attempt_id, flow_id = [uuid.uuid4().hex for _ in range(3)]
    age = 5 if execution == "expired" else 120
    sql(
        f"""INSERT INTO "Invoices" ("Id","StoreDataId","Status","Blob2","Created","Currency","Amount","Archived") VALUES ({q(invoice_id)},{q(store)},'Expired',jsonb_build_object('expirationTime',floor(extract(epoch from now()-interval '{age} minutes')),'currency','USD','price',1),now()-interval '3 hours','USD',1,false)"""
    )
    request = {
        "amount": "1",
        "currency": "USD",
        "expiresIn": 900,
        "baseUrl": provider_url,
        "memo": {"invoiceId": invoice_id, "paymentAttemptId": attempt_id},
        "settlementConfig": {
            "strategy": "cheapest",
            "settlements": [
                {
                    "chainName": "SOL",
                    "chainId": "101",
                    "tokenAddress": "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v",
                    "symbol": "USDC",
                    "tokenDecimals": 6,
                }
            ],
        },
        "destinationConfig": {
            "destinations": [
                {
                    "chainName": "SOL",
                    "type": "address",
                    "identifier": "11111111111111111111111111111111",
                }
            ]
        },
    }
    provider_flows[flow_id] = dict(
        request,
        id=flow_id,
        mode="payment",
        executionState=execution,
        settlementState=settlement,
        txHash=source_tx,
    )
    sql(
        f"""INSERT INTO "Fireblocks".fireblocks_payment_attempts (id,store_id,invoice_id,attempt_number,created_at,expires_at,api_endpoint,environment_id,requested_usd,creation_request,state,flow_id) VALUES ({q(attempt_id)},{q(store)},{q(invoice_id)},1,now()-interval '3 hours',now()-interval '{age} minutes',{q(provider_url)},'fixture-environment',1,{q(json.dumps(request))},1,{q(flow_id)})"""
    )
    page = get(f"/stores/{store}/fireblocks")
    page, _url = post(form(page, "/reset-network"), {"confirmed": "true"})
    if execution != "expired":
        assert (
            "unresolved Flow attempts" in page
            and "settlement settling" in page
            and "funds sent" in page
        )
        force = next(
            f for f in Forms(page).forms if f["fields"].get("resetAnyway") == "true"
        )
        page, _url = post(
            force, {"confirmed": "true", "acceptManualAccounting": "true"}
        )
    assert "Fireblocks setup reset." in page, sql(
        f"""SELECT state::text || ':' || coalesce(error, '') FROM "Fireblocks".fireblocks_payment_attempts WHERE id={q(attempt_id)}"""
    )
    assert (
        sql(
            f"""SELECT state FROM "Fireblocks".fireblocks_payment_attempts WHERE id={q(attempt_id)}"""
        )
        == expected_state
    )
    fresh = form(get(f"/stores/{store}/fireblocks"), "/fireblocks")["fields"]
    assert (
        fresh["UseBaseSepoliaTestnet"] == "true"
        and fresh["Enabled"] == "false"
        and fresh["ApiCredential"] == ""
    )
    print(
        f"PASS: authenticated settings UI with authenticated-read fixture: execution {execution}, settlement {settlement}; {'ordinary reset immediately succeeds before one-hour grace' if execution == 'expired' else 'ordinary reset denied with funding evidence; explicit aged override preserves manual/unresolved history'}."
    )
provider.shutdown()
print(
    "Fixture-only local BTCPay 2.4.7, cookie authentication, antiforgery and actual Razor forms over HTTP. No hosted provider, payer payment, transfer, or production/staging credentials used. This is not a browser automation test."
)

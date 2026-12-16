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
import urllib.error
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
parser.add_argument("--wallet", action="store_true")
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
if args.wallet:
    wallet_url = f"/stores/{a}/fireblocks"
    wallet_fields = {
        "walletEnvironment": "00000000-0000-4000-8000-000000000001",
        "walletToken": "fixture-wallet-token-not-a-credential",
        "recoveryPassphrase": "fixture passphrase not a credential",
    }
    address = "11111111111111111111111111111112"
    inactive = get(wallet_url)
    assert "Use as Flow settlement address" not in inactive
    assert form(inactive, "/fireblocks")["fields"]["Enabled"] == "false"
    generate = form(inactive, "/wallet/generate")
    with http.open(urllib.request.Request(
        BASE + generate["action"], data=urllib.parse.urlencode(generate["fields"] | wallet_fields).encode(), method="POST"
    )) as download:
        backup = download.read()
        assert backup.startswith(b"FBWALLET\x01")
        assert "no-store" in download.headers["Cache-Control"]
        assert "fireblocks-solana-wallet-v1.fbw" in download.headers["Content-Disposition"]
    assert address.encode() not in backup
    inactive = get(wallet_url)
    assert "Active wallet address" not in inactive
    assert form(inactive, "/fireblocks")["fields"]["SolanaDestinationAddress"] == ""

    def upload(page, fields):
        activation = form(page, "/wallet/activate")
        boundary = uuid.uuid4().hex
        data = bytearray()
        for name, value in (activation["fields"] | fields).items():
            if name != "recoveryPackage":
                data.extend(f'--{boundary}\r\nContent-Disposition: form-data; name="{name}"\r\n\r\n{value}\r\n'.encode())
        data.extend(f'--{boundary}\r\nContent-Disposition: form-data; name="recoveryPackage"; filename="fixture.fbw"\r\nContent-Type: application/octet-stream\r\n\r\n'.encode())
        data.extend(backup)
        data.extend(f"\r\n--{boundary}--\r\n".encode())
        with http.open(urllib.request.Request(
            BASE + activation["action"], data=bytes(data), method="POST",
            headers={"Content-Type": f"multipart/form-data; boundary={boundary}"}
        )) as response:
            return response.read().decode()

    rejected = upload(inactive, wallet_fields | {"recoveryPassphrase": "fixture wrong passphrase"})
    assert "could not be authenticated" in rejected and "Active wallet address" not in rejected
    rejected_cases = {
        "fixture-code-WALLET_AUTH": ("WALLET_AUTH", "could not authenticate with Dynamic"),
        "fixture-code-WALLET_LOOKUP": ("WALLET_LOOKUP", "could not look up the wallet"),
        "fixture-code-WALLET_IDENTITY": ("WALLET_IDENTITY", "wallet identity could not be matched"),
        "fixture-code-WALLET_SHARES": ("WALLET_SHARES", "could not reconstruct the recovery shares"),
        "fixture-code-WALLET_SIGN": ("WALLET_SIGN", "could not sign the challenge"),
        "fixture-code-WALLET_VERIFY": ("WALLET_VERIFY", "could not verify the returned challenge signature"),
        "fixture-timeout": ("WALLET_TIMEOUT", "BTCPay stopped waiting"),
        **dict.fromkeys(("fixture-code-fixture-raw-wallet-output-do-not-leak", "fixture-code-IDENTITY_MASK_7",
                        "fixture-unexpected-exit", "fixture-malformed-reply", "fixture-extra-field", "fixture-false-proof"),
                       ("WALLET_SIGNER", "signer could not complete the request")),
    }
    for denied_token, (code, message) in rejected_cases.items():
        rejected = upload(rejected, wallet_fields | {"walletToken": denied_token})
        assert f"[{code}]" in rejected and message in rejected, code
        assert "Active wallet address" not in rejected
        assert form(rejected, "/fireblocks")["fields"]["SolanaDestinationAddress"] == ""
        assert form(rejected, "/fireblocks")["fields"]["Enabled"] == "false"
        assert all(value not in rejected for value in (
            denied_token, wallet_fields["recoveryPassphrase"], "fixture-raw-wallet-output-do-not-leak",
            "fixture-only-not-a-real-share", "AssertionError", "IDENTITY_MASK_"
        )), code
    active = upload(rejected, wallet_fields)
    existing_binding = form(active, "/wallet/clear")["fields"]["bindingId"]
    duplicate = upload(inactive, wallet_fields | {"walletToken": "fixture-code-WALLET_VERIFY"})
    assert "already has a local wallet setup" in duplicate and "[WALLET_VERIFY]" not in duplicate
    assert form(duplicate, "/wallet/clear")["fields"]["bindingId"] == existing_binding
    print("PASS: six allowlisted stage messages, caller timeout, generic unknown/malformed/failed-exit fallback, redaction and no replacement of active signer.")
    assert "Solana wallet active." in active and "Active wallet address" in active and address in active
    assert "Use as Flow settlement address" in active
    assert form(active, "/fireblocks")["fields"]["SolanaDestinationAddress"] == ""
    assert form(active, "/fireblocks")["fields"]["Enabled"] == "false"
    assert all(value not in active for value in (wallet_fields["walletToken"], wallet_fields["recoveryPassphrase"], "fixture-only-not-a-real-share"))
    flow_fields = {
        "Enabled": "true", "UseBaseSepoliaTestnet": "true", "EnvironmentId": "fixture-flow-env",
        "ApiCredential": "fixture-flow-token", "WebhookSecret": "fixture-flow-webhook-secret",
        "SolanaDestinationAddress": "0x1111111111111111111111111111111111111111",
    }
    rejected, _ = post(form(active, "/fireblocks"), flow_fields)
    assert "Reset Fireblocks setup and change network before selecting Base Sepolia" in rejected
    saved, _ = post(form(get(wallet_url), "/fireblocks"), flow_fields | {
        "UseBaseSepoliaTestnet": "false", "SolanaDestinationAddress": address
    })
    assert "Fireblocks Flow settings saved." in saved
    settings = json.dumps(api("GET", f"/api/v1/stores/{a}/payment-methods/FIREBLOCKS-FLOW?includeConfig=true"))
    for value in (wallet_fields["walletToken"], "fixture-wallet", "fixture-only-not-a-real-share", "protectedState"):
        assert value not in settings
    # Actual manual sweep forms with a no-network fixture subprocess.
    sweep_url = f"/stores/{a}/fireblocks/sweeps"
    sweep_page = get(sweep_url)
    assert "Save recipient only" in sweep_page and "pooled wallet balance" in sweep_page
    recipient = "11111111111111111111111111111113"
    sweep_page, _ = post(form(sweep_page, "/sweeps/recipient"), {"address": recipient})
    assert "No funds moved" in sweep_page and recipient in sweep_page
    sweep_page, _ = post(form(sweep_page, "/sweeps/review"), {"amount": "1.000001"})
    assert "1.000001 USDC" in sweep_page and "0.002039280 SOL" in sweep_page
    confirmation = form(sweep_page, "/sweeps/confirm")
    sweep_page, _ = post(confirmation, {"confirmed": "true"})
    assert "Pending reconciliation" in sweep_page and "fixture-public-sweep-signature" in sweep_page
    sweep_page, _ = post(confirmation, {"confirmed": "true"})
    assert "Pending reconciliation" in sweep_page
    blocked, _ = post(form(get(wallet_url), "/wallet/clear"), {"confirmed": "true"})
    assert "pending reconciliation" in blocked and "Active wallet address" in blocked
    sweep_page, _ = post(form(get(sweep_url), "/sweeps/track"), {})
    assert "Pending reconciliation" in sweep_page
    # Fixture-only finality evidence (not a real-chain acceptance result).
    sql(f'''UPDATE "StoreSettings" SET "Value"=jsonb_set("Value", '{{0,state}}', '"Succeeded"') WHERE "StoreId"='{a}' AND "Name"='Fireblocks.SolanaSweepHistory' ''')
    assert "Verified success (finalized)" in get(sweep_url)
    print("PASS: separate recipient save, exact review including rent, mandatory confirmation, duplicate submission, pending tracking and clear guard through installed forms (mock chain).")
    detached, _ = post(form(get(wallet_url), "/wallet/clear"), {"confirmed": "true"})
    assert "Local signing access detached." in detached and "Active wallet address" not in detached
    assert form(detached, "/fireblocks")["fields"]["SolanaDestinationAddress"] == address
    assert form(detached, "/fireblocks")["fields"]["Enabled"] == "true"
    restored = upload(detached, wallet_fields)
    assert "Solana wallet active." in restored and address in restored and "Active wallet address" in restored
    assert "Active wallet address" not in get(f"/stores/{b}/fireblocks")
    after_restore = get(sweep_url)
    assert recipient not in form(after_restore, "/sweeps/recipient")["fields"].get("address", "")
    assert "Confirm and submit" not in after_restore and "Verified success (finalized)" in after_restore
    print("PASS: disposable installed plugin, real cookie-authenticated generate/download/activate/clear/restore forms, no-cache, no implicit Flow save, Base Sepolia denied, and other store unchanged. Fake signer subprocess only; no external wallet or funds.")
    raise SystemExit(0)
unconfigured = get(f"/stores/{a}/fireblocks")
assert form(unconfigured, "/fireblocks")["fields"]["Enabled"] == "false"
assert "optional Dynamic wallet signer is not installed" in unconfigured
assert "Active wallet address" not in unconfigured
configure(a)
configure(b)

# Verify authorization against real host middleware, not controller doubles.
class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *_args, **_kwargs):
        return None


wallet_path = f"/stores/{a}/fireblocks/wallet"
owner_page = get(f"/stores/{a}/fireblocks")
assert "optional Dynamic wallet signer is not installed" in owner_page
assert "Use as Flow settlement address" not in owner_page


def denied_wallet_post(opener, path, fields):
    request = urllib.request.Request(
        BASE + path, data=urllib.parse.urlencode(fields).encode(), method="POST"
    )
    try:
        opener.open(request).close()
    except urllib.error.HTTPError as error:
        return error.code, error.headers.get("Location", "")
    raise AssertionError("Wallet route accepted a denied request")


assert denied_wallet_post(http, wallet_path + "/clear", {"confirmed": "true"})[0] == 400
assert denied_wallet_post(http, f"/stores/{a}/fireblocks/sweeps/confirm", {"confirmed": "true"})[0] == 400
owner_http, owner_basic = http, basic
outsider = "fixture-" + uuid.uuid4().hex + "@example.test"
api("POST", "/api/v1/users", {"email": outsider, "password": password, "isAdministrator": False})
outsider_cookies = CookieJar()
http = urllib.request.build_opener(
    urllib.request.ProxyHandler({}), urllib.request.HTTPCookieProcessor(outsider_cookies)
)
basic = base64.b64encode(f"{outsider}:{password}".encode()).decode()
_, outsider_url = post(Forms(get("/login")).forms[0], {"Email": outsider, "Password": password, "Method": "Password"})
assert "/login" not in urllib.parse.urlsplit(outsider_url).path
outsider_store = api("POST", "/api/v1/stores", {"name": "Wallet authorization fixture"})["id"]
csrf = form(get(f"/stores/{outsider_store}/fireblocks"), "/fireblocks")["fields"]["__RequestVerificationToken"]
no_redirect = urllib.request.build_opener(
    urllib.request.ProxyHandler({}), urllib.request.HTTPCookieProcessor(outsider_cookies), NoRedirect()
)
try:
    no_redirect.open(BASE + f"/stores/{a}/fireblocks").close()
except urllib.error.HTTPError as error:
    assert error.code in (403, 404) or (
        error.code == 302 and urllib.parse.urlsplit(error.headers.get("Location", "")).path.lower()
        in ("/errors/403", "/errors/404")
    )
else:
    raise AssertionError("Settings page accepted a cross-store request")
for action in ("generate", "activate", "clear"):
    code, location = denied_wallet_post(no_redirect, wallet_path + "/" + action, {
        "__RequestVerificationToken": csrf, "confirmed": "true"
    })
    redirect_path = urllib.parse.urlsplit(location).path.lower()
    assert code in (403, 404) or (code == 302 and redirect_path in ("/errors/403", "/errors/404")), (action, code, redirect_path)
for action in ("recipient", "review", "confirm", "track"):
    code, location = denied_wallet_post(no_redirect, f"/stores/{a}/fireblocks/sweeps/" + action, {
        "__RequestVerificationToken": csrf, "confirmed": "true", "amount": "1"
    })
    redirect_path = urllib.parse.urlsplit(location).path.lower()
    assert code in (403, 404) or (code == 302 and redirect_path in ("/errors/403", "/errors/404")), (action, code)
http, basic = owner_http, owner_basic
print("PASS: address-only UI without the signer; wallet and sweep POST antiforgery and cross-store authorization denial.")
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
    "Fixture-only local BTCPay 2.5.0, cookie authentication, antiforgery and actual Razor forms over HTTP. No hosted provider, payer payment, transfer, or production/staging credentials used. This is not a browser automation test."
)

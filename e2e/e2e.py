#!/usr/bin/env python3
"""ZKAS BTCPay plugin end-to-end run on a private devnet (session df69).

Drives: walletd (payer + watch-only merchant), zkas-gateway, BTCPay Server with the plugin.
Every check prints PASS/FAIL with its evidence. Secrets live only under E (0600)."""
import base64, json, os, secrets, subprocess, sys, time, urllib.error, urllib.request

B = "/root/zkas/btcpay"
E = f"{B}/e2e"
W = f"{B}/work/zkas-btcpay-plugin"
R = "/root/zkas/rel-node-1012/target/release"
WALLETD = "http://127.0.0.1:8781"
GATEWAY = "http://127.0.0.1:8790"
BTCPAY = "http://127.0.0.1:8795"
PMI = "ZKAS-CHAIN"
SOMPI = 100_000_000
results = []


def log(*a):
    print(time.strftime("%H:%M:%S"), *a, flush=True)


def check(name, ok, detail=""):
    results.append((name, bool(ok)))
    log("PASS" if ok else "FAIL", name, detail)
    return ok


def http(method, url, body=None, headers=None, basic=None, raw=False, timeout=60):
    data = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(url, data=data, method=method)
    req.add_header("Content-Type", "application/json")
    for k, v in (headers or {}).items():
        req.add_header(k, v)
    if basic:
        req.add_header("Authorization", "Basic " + base64.b64encode(f"{basic[0]}:{basic[1]}".encode()).decode())
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            text = r.read()
            return r.status, (text if raw else (json.loads(text) if text else None))
    except urllib.error.HTTPError as e:
        text = e.read()
        try:
            return e.code, json.loads(text)
        except Exception:
            return e.code, text.decode(errors="replace")[:500]
    except Exception as e:
        return 0, str(e)


def secret_file(name, make):
    path = f"{E}/{name}"
    if os.path.exists(path):
        return open(path).read().strip()
    value = make()
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    os.write(fd, value.encode())
    os.close(fd)
    return value


def wait(what, fn, timeout, every=5):
    end = time.time() + timeout
    last = None
    while time.time() < end:
        last = fn()
        if last:
            return last
        time.sleep(every)
    log("timeout waiting for", what)
    return None


def wd(method, path, token, body=None):
    return http(method, WALLETD + path, body, {"x-wallet-token": token})


# ---------------------------------------------------------------- wallets
def setup_wallets():
    status, addr = wd("GET", "/api/wallet/address", "payer")
    if status != 200:
        status, created = wd("POST", "/api/wallet/create", "payer")
        check("payer wallet created", status == 200, str(status))
        addr = {"address": created["address"]}
    payer = addr["address"]
    log("payer", payer)

    def fvk_from(seed):
        p = subprocess.run([f"{B}/gw-target/release/examples/viewing_key", "devnet"], input=seed, capture_output=True, text=True)
        if p.returncode != 0:
            return None
        lines = dict(l.split("=", 1) for l in p.stdout.splitlines() if "=" in l)
        first = [l for l in p.stdout.splitlines() if l.startswith("first invoice address:")][0].split(": ")[1]
        return lines["ZKAS_GATEWAY_FVK"], first

    # Not every 32 bytes is a valid Orchard spending key: draw again under a new name (nothing is
    # deleted on this box).
    for attempt in range(20):
        seed = secret_file(f"merchant.seed.{attempt}", lambda: secrets.token_hex(32))
        got = fvk_from(seed)
        if got:
            break
    fvk, first_addr = got
    check("merchant viewing key derived", len(fvk) == 192 and first_addr.startswith("zkasdev:"), first_addr)
    status, _ = wd("GET", "/api/wallet/address", "merchant")
    if status != 200:
        tip = http("GET", WALLETD + "/api/status")[1].get("daa_score", 0)
        status, body = wd("POST", "/api/wallet/watch", "merchant", {"fvk_hex": fvk, "birthday": max(0, tip - 100)})
        check("merchant watch-only wallet registered", status == 200, str(body)[:200])
    return payer, fvk


def payer_spendable():
    s, b = wd("GET", "/api/status", "payer")
    return int(b.get("spendable_sompi", 0)) if s == 200 else 0


def start_miner(payer):
    if subprocess.run(["tmux", "has-session", "-t", "bpe-miner"], capture_output=True).returncode == 0:
        return
    script = f"{E}/mine.sh"
    with open(script, "w") as f:
        f.write(f"#!/bin/bash\nwhile true; do timeout 40 nice -n 19 {R}/zkas-miner -s 127.0.0.1:18710 --network devnet -t 2 -a {payer} >> {E}/logs/miner.log 2>&1; done\n")
    os.chmod(script, 0o755)
    subprocess.run(["tmux", "new-session", "-d", "-s", "bpe-miner", script])


def send(to, sompi, patience=2400):
    """Pay from the payer wallet. A young devnet has no final anchor yet: the node refuses with
    'anchor not final' until the chain is deep enough, so that one answer is retried."""
    end = time.time() + patience
    while True:
        s, b = wd("POST", "/api/wallet/send", "payer", {"to": to, "amount_sompi": sompi})
        log("send", sompi, "->", to[:24], "…", s, str(b)[:240])
        if s == 200:
            return True, b
        # A young devnet: no final anchor yet, or a scheduled network upgrade just around the tip.
        retryable = s == 503 or "anchor not final" in str(b)
        if not retryable or time.time() > end:
            return False, b
        time.sleep(30)


# ---------------------------------------------------------------- gateway
def start_gateway(fvk, api_key):
    if subprocess.run(["tmux", "has-session", "-t", "bpe-gateway"], capture_output=True).returncode == 0:
        return
    env = {
        "ZKAS_GATEWAY_FVK": fvk, "ZKAS_GATEWAY_NETWORK": "devnet", "ZKAS_GATEWAY_PUBLIC_URL": GATEWAY,
        "ZKAS_GATEWAY_API_KEY": api_key, "ZKAS_GATEWAY_WEBHOOK_SECRET": secret_file("webhook.secret", lambda: secrets.token_hex(24)),
        "ZKAS_WALLETD_URL": WALLETD, "ZKAS_WALLET_TOKEN": "merchant", "ZKAS_GATEWAY_LISTEN": "127.0.0.1:8790",
        "ZKAS_GATEWAY_STATE": f"{E}/gateway/state.json",
    }
    envfile = f"{E}/gateway/env"
    fd = os.open(envfile, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    os.write(fd, "".join(f"export {k}={v}\n" for k, v in env.items()).encode())
    os.close(fd)
    subprocess.run(["tmux", "new-session", "-d", "-s", "bpe-gateway",
                    f"bash -c 'source {envfile}; exec nice -n 19 {B}/gw-target/release/zkas-gateway >> {E}/logs/gateway.log 2>&1'"])


def gw(method, path, key, body=None):
    return http(method, GATEWAY + path, body, {"Authorization": f"Bearer {key}"})


# ---------------------------------------------------------------- BTCPay
def start_btcpay():
    if subprocess.run(["tmux", "has-session", "-t", "bpe-btcpay"], capture_output=True).returncode == 0:
        return
    env = "/var/tmp/zkas-bpe-pg/usr/lib/x86_64-linux-gnu"
    subprocess.run(f"LD_LIBRARY_PATH={env} /var/tmp/zkas-bpe-pg/usr/lib/postgresql/14/bin/createdb -h 127.0.0.1 -p 55433 -U btcpay btcpay", shell=True, capture_output=True)
    dll = f"{W}/Plugins/Zkas/bin/Debug/net10.0/BTCPayServer.Plugins.Zkas.dll"
    project = f"{W}/submodules/btcpayserver/BTCPayServer"
    cmd = (f"cd {project} && export DOTNET_ROOT={B}/dotnet PATH={B}/dotnet:$PATH DOTNET_CLI_TELEMETRY_OPTOUT=1 "
           + f"BTCPAY_PLUGINDIR={E}/btcpaydata/Plugins "
           + ("" if os.environ.get("E2E_PLUGIN_MODE") == "installed" else f"BTCPAY_DEBUG_PLUGINS={dll} ")
           + f"&& exec nice -n 19 dotnet bin/Debug/net10.0/BTCPayServer.dll --network=regtest --chains=zkas "
           f"'--postgres=User ID=btcpay;Host=127.0.0.1;Port=55433;Database=btcpay' --bind=127.0.0.1 --port=8795 --datadir={E}/btcpaydata "
           f">> {E}/logs/btcpay.log 2>&1")
    subprocess.run(["tmux", "new-session", "-d", "-s", "bpe-btcpay", f"bash -c \"{cmd}\""])


def bp(method, path, key=None, body=None, basic=None):
    headers = {"Authorization": f"token {key}"} if key else {}
    return http(method, BTCPAY + path, body, headers, basic)


def invoice(key, store, amount, currency="ZKAS", speed="HighSpeed", minutes=60):
    s, inv = bp("POST", f"/api/v1/stores/{store}/invoices", key, {
        "amount": str(amount), "currency": currency,
        "checkout": {"speedPolicy": speed, "paymentMethods": [PMI], "expirationMinutes": minutes, "monitoringMinutes": 240},
    })
    return s, inv


def zkas_method(key, store, inv_id):
    s, methods = bp("GET", f"/api/v1/stores/{store}/invoices/{inv_id}/payment-methods", key)
    if s != 200:
        return None
    return next((m for m in methods if m.get("paymentMethodId") == PMI), None)


def inv_state(key, store, inv_id):
    s, i = bp("GET", f"/api/v1/stores/{store}/invoices/{inv_id}", key)
    return (i.get("status"), i.get("additionalStatus")) if s == 200 else (None, None)


def to_sompi(decimal_text):
    whole, _, frac = str(decimal_text).partition(".")
    return int(whole) * SOMPI + int((frac + "00000000")[:8] or 0)


# ---------------------------------------------------------------- run
def main():
    payer, fvk = setup_wallets()
    start_miner(payer)
    log("waiting for the payer's coinbase to mature")
    if not check("payer has spendable funds", wait("funds", lambda: payer_spendable() >= 50 * SOMPI, 5400, 30), f"{payer_spendable()} sompi"):
        return
    gw_key = secret_file("gateway.key", lambda: secrets.token_hex(24))
    start_gateway(fvk, gw_key)
    st = wait("gateway status", lambda: (lambda r: r[1] if r[0] == 200 and r[1]["chain"]["walletSynced"] else None)(gw("GET", "/api/v1/status", gw_key)), 600)
    check("gateway up on devnet and synced", st and st["network"] == "devnet", str(st)[:200])
    check("gateway refuses a wrong key", gw("GET", "/api/v1/status", "wrong")[0] == 401)

    start_btcpay()
    check("BTCPay up", wait("btcpay health", lambda: bp("GET", "/api/v1/health")[0] == 200, 900, 10))

    admin = ("admin@e2e.local", secret_file("admin.password", lambda: secrets.token_urlsafe(18)))
    bp("POST", "/api/v1/users", None, {"email": admin[0], "password": admin[1], "isAdministrator": True})
    def make_key():
        s, k = bp("POST", "/api/v1/api-keys", None, {"label": "e2e", "permissions": ["unrestricted"]}, basic=admin)
        return k["apiKey"] if s == 200 else ""
    key = secret_file("admin.apikey", make_key)
    check("admin API key", key and bp("GET", "/api/v1/users/me", key)[0] == 200)
    s, store = bp("POST", "/api/v1/stores", key, {"name": "ZKAS e2e", "defaultCurrency": "USD"})
    check("store created", s == 200, str(store)[:120])
    sid = store["id"]

    # --- settings validation
    s, b = bp("PUT", f"/api/v1/stores/{sid}/payment-methods/{PMI}", key, {"enabled": True, "config": {"gatewayUrl": "ftp://127.0.0.1", "apiKey": gw_key}})
    check("non-http gateway URL refused", s == 422, str(b)[:200])
    # That refusal text exists only in the plugin's ValidatePaymentMethodConfig: the plugin is loaded.
    check("plugin loaded (its own validation answered)", "the gateway URL must be http or https" in str(b), "")
    s, b = bp("PUT", f"/api/v1/stores/{sid}/payment-methods/{PMI}", key, {"enabled": True, "config": {"gatewayUrl": GATEWAY + "/", "apiKey": gw_key, "settlementDepth": 2000}})
    check("ZKAS enabled with gateway, depth 2000", s == 200 and b.get("enabled") is True, str(b)[:300])

    # --- non-admin store owner may not point the server at another URL
    owner = (f"owner-{secrets.token_hex(3)}@e2e.local", secrets.token_urlsafe(18))
    s, u = bp("POST", "/api/v1/users", key, {"email": owner[0], "password": owner[1], "isAdministrator": False})
    check("non-admin user created", s in (200, 201), str(u)[:120])
    s, b = bp("POST", f"/api/v1/stores/{sid}/users", key, {"id": u["id"], "storeRole": "Owner", "requireInvitation": False})
    check("non-admin user added as store owner", s == 200, f"{s} {str(b)[:160]}")
    s, ok_key = bp("POST", "/api/v1/api-keys", None, {"label": "owner", "permissions": [f"btcpay.store.canmodifystoresettings:{sid}"]}, basic=owner)
    check("store owner API key", s == 200, f"{s} {str(ok_key)[:160]}")
    okey = ok_key.get("apiKey") if isinstance(ok_key, dict) else None
    s, b = bp("PUT", f"/api/v1/stores/{sid}", okey, {"name": "ZKAS e2e (renamed by owner)", "defaultCurrency": "USD"})
    check("store owner key can modify the store", s == 200, f"{s} {str(b)[:160]}")
    s, b = bp("PUT", f"/api/v1/stores/{sid}/payment-methods/{PMI}", okey, {"config": {"gatewayUrl": "http://169.254.169.254", "apiKey": "x"}})
    check("store owner cannot change the gateway URL (server admin only)",
          s == 403 and isinstance(b, dict) and b.get("missingPermission") == "btcpay.server.canmodifyserversettings", f"{s} {str(b)[:240]}")
    s, b = bp("PUT", f"/api/v1/stores/{sid}/payment-methods/{PMI}", okey, {"enabled": True})
    check("store owner can still toggle ZKAS", s == 200, f"{s} {str(b)[:160]}")
    s, b = bp("GET", f"/api/v1/stores/{sid}/payment-methods/{PMI}?includeConfig=true", key)
    check("config unchanged after the refused change", s == 200 and b["config"]["gatewayUrl"] == GATEWAY, str(b.get("config", {}).get("gatewayUrl")))

    # --- S1: exact payment, deep policy, Processing -> Settled
    s, inv = invoice(key, sid, "1.5")
    check("S1 invoice created", s == 200, str(inv)[:160])
    m = zkas_method(key, sid, inv["id"])
    dest = m and m.get("destination")
    check("S1 ZKAS address is a devnet shielded address", dest and dest.startswith("zkasdev:"), str(dest))
    check("S1 payment link carries the decimal amount and the invoice memo",
          m and m.get("paymentLink") == f"{dest}?amount=1.5&memo=Invoice%20{inv['id']}", str(m and m.get("paymentLink")))
    s, q = gw("POST", "/api/v1/invoices/query", gw_key, {"orderIds": [inv["id"]]})
    check("S1 gateway invoice carries the store depth", s == 200 and q["invoices"][0]["requiredBlueScore"] == 2000 and q["invoices"][0]["address"] == dest, str(q)[:200])
    t0 = time.time()
    check("S1 payment sent", send(dest, 150_000_000)[0])
    seen = wait("S1 payment seen", lambda: (lambda mm: mm and mm.get("payments") and mm["payments"][0])(zkas_method(key, sid, inv["id"])), 900, 5)
    check("S1 payment recorded in BTCPay", seen, f"{str(seen)[:200]} after {int(time.time() - t0)} s")
    check("S1 first status is Processing (depth below 2000)", seen and seen.get("status") == "Processing", str(seen and seen.get("status")))
    settled = wait("S1 settled", lambda: inv_state(key, sid, inv["id"])[0] == "Settled", 900, 10)
    check("S1 invoice Settled", settled, f"{inv_state(key, sid, inv['id'])} after {int(time.time() - t0)} s")
    mm = zkas_method(key, sid, inv["id"])
    check("S1 one payment of exactly 1.5", mm and len(mm["payments"]) == 1 and to_sompi(mm["payments"][0]["value"]) == 150_000_000, str(mm and mm["payments"]))

    # --- faster policy for the rest; an empty key keeps the stored one
    s, b = bp("PUT", f"/api/v1/stores/{sid}/payment-methods/{PMI}", key, {"config": {"gatewayUrl": GATEWAY, "apiKey": "", "settlementDepth": 10}})
    check("blank API key keeps the stored key", s == 200, str(b)[:200])

    # --- S3: partial then the rest
    s, inv3 = invoice(key, sid, "2")
    d3 = zkas_method(key, sid, inv3["id"])["destination"]
    send(d3, 50_000_000)
    partial = wait("S3 partial", lambda: inv_state(key, sid, inv3["id"])[1] == "PaidPartial", 900, 10)
    check("S3 half paid -> PaidPartial", partial, str(inv_state(key, sid, inv3["id"])))
    m3 = zkas_method(key, sid, inv3["id"])
    check("S3 due is the remaining 1.5", m3 and to_sompi(m3["due"]) == 150_000_000, str(m3 and m3.get("due")))
    send(m3["destination"], 150_000_000)
    check("S3 settled after the rest", wait("S3 settled", lambda: inv_state(key, sid, inv3["id"])[0] == "Settled", 900, 10), str(inv_state(key, sid, inv3["id"])))

    # --- S4: overpayment
    s, inv4 = invoice(key, sid, "1")
    send(zkas_method(key, sid, inv4["id"])["destination"], 130_000_000)
    check("S4 overpaid -> Settled / PaidOver", wait("S4", lambda: inv_state(key, sid, inv4["id"]) == ("Settled", "PaidOver"), 900, 10), str(inv_state(key, sid, inv4["id"])))

    # --- S5: gateway down while the payment lands
    s, inv5 = invoice(key, sid, "1")
    d5 = zkas_method(key, sid, inv5["id"])["destination"]
    subprocess.run(["tmux", "kill-session", "-t", "bpe-gateway"])
    send(d5, 100_000_000)
    time.sleep(300)
    check("S5 nothing recorded while the gateway is down", inv_state(key, sid, inv5["id"])[0] == "New", str(inv_state(key, sid, inv5["id"])))
    start_gateway(fvk, gw_key)
    check("S5 settled once the gateway is back", wait("S5", lambda: inv_state(key, sid, inv5["id"])[0] == "Settled", 900, 10), str(inv_state(key, sid, inv5["id"])))

    # --- S2: fiat invoice priced from NonKYC
    s, inv2 = invoice(key, sid, "0.05", currency="USD")
    m2 = s == 200 and zkas_method(key, sid, inv2["id"])
    check("S2 USD invoice offers ZKAS at a NonKYC-derived rate", m2 and m2.get("rate") and float(m2["rate"]) > 0, f"{s} {str(m2)[:300] if m2 else inv2}")
    if m2:
        send(m2["destination"], to_sompi(m2["due"]))
        check("S2 settled", wait("S2", lambda: inv_state(key, sid, inv2["id"])[0] == "Settled", 900, 10), str(inv_state(key, sid, inv2["id"])))

    # --- S7: wrong gateway key -> ZKAS not offered, never a broken address
    bp("PUT", f"/api/v1/stores/{sid}/payment-methods/{PMI}", key, {"config": {"gatewayUrl": GATEWAY, "apiKey": "definitely-wrong", "settlementDepth": 10}})
    s, inv7 = invoice(key, sid, "1")
    m7 = s == 200 and zkas_method(key, sid, inv7["id"])
    check("S7 wrong key: no ZKAS address offered", not (m7 and m7.get("destination")), f"{s} {str(inv7)[:200]} {str(m7)[:200]}")
    bp("PUT", f"/api/v1/stores/{sid}/payment-methods/{PMI}", key, {"config": {"gatewayUrl": GATEWAY, "apiKey": gw_key, "settlementDepth": 10}})

    # --- S8: checkout page and logo
    s, page = http("GET", f"{BTCPAY}/i/{inv['id']}", raw=True)
    check("S8 checkout page renders", s == 200, str(s))
    s, png = http("GET", f"{BTCPAY}/zkas.png", raw=True)
    check("S8 ZKAS logo served", s == 200 and png[:4] == b"\x89PNG", str(s))

    # --- S9: the settings page, as a signed-in server admin
    import http.cookiejar as cookiejar, re, urllib.parse
    jar = cookiejar.CookieJar()
    opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(jar))

    def form_token(html):
        m = re.search(r'name="__RequestVerificationToken" type="hidden" value="([^"]+)"', html)
        return m.group(1) if m else ""

    html = opener.open(f"{BTCPAY}/login").read().decode()
    body = urllib.parse.urlencode({"Email": admin[0], "Password": admin[1], "Method": "Password", "__RequestVerificationToken": form_token(html)}).encode()
    opener.open(urllib.request.Request(f"{BTCPAY}/login", data=body, method="POST")).read()
    page = opener.open(f"{BTCPAY}/stores/{sid}/zkas").read().decode()
    check("S9 settings page shows the gateway's network and chain", "Gateway network: <strong>devnet</strong>" in page and "Chain tip (DAA)" in page,
          re.sub(r"\s+", " ", page[page.find("Gateway network"):page.find("Gateway network") + 160]))
    body = urllib.parse.urlencode({"Enabled": "true", "GatewayUrl": GATEWAY, "ApiKey": "", "UseCustomDepth": "true", "CustomDepth": "10",
                                   "command": "test", "__RequestVerificationToken": form_token(page)}).encode()
    page = opener.open(urllib.request.Request(f"{BTCPAY}/stores/{sid}/zkas", data=body, method="POST")).read().decode()
    check("S9 'Test connection' keeps the stored key and reaches the gateway", "Wallet synced: yes" in page and "text-danger\">Gateway:" not in page, "")

    # --- cross-check gateway vs BTCPay
    ids = [inv["id"], inv3["id"], inv4["id"], inv5["id"]]
    s, q = gw("POST", "/api/v1/invoices/query", gw_key, {"orderIds": ids})
    gw_total = sum(int(p["amountSompi"]) for i in q["invoices"] for p in i["payments"])
    bp_total = sum(to_sompi(p["value"]) for i in ids for p in zkas_method(key, sid, i)["payments"])
    check("gateway and BTCPay agree on every sompi", gw_total == bp_total == 150_000_000 + 200_000_000 + 130_000_000 + 100_000_000, f"gateway {gw_total} btcpay {bp_total}")


if __name__ == "__main__":
    try:
        main()
    finally:
        passed = sum(1 for _, ok in results if ok)
        log(f"SUMMARY {passed}/{len(results)} passed")
        for name, ok in results:
            if not ok:
                log("FAILED:", name)
        print("E2E_DONE", flush=True)

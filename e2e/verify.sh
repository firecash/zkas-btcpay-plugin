#!/bin/bash
# Review fixes, re-verified end to end (session df69). Creates files only; deletes nothing.
set -u
B=/root/zkas/btcpay; E=$B/e2e; L=$B/verify.log
export DOTNET_ROOT=$B/dotnet DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NUGET_PACKAGES=$B/nuget
export PATH=$B/dotnet:$HOME/.cargo/bin:$PATH
: > $L
echo "$(date -u +%FT%TZ) work-df69: btcpay plugin review fixes: plugin tests, gateway tests+build, repack, gateway guard test, e2e (ports 18710/8781/8790/8791/55433/8795); nice 19 under HEAVY.lock" >> /root/zkas/COORD.log

echo "== 1 plugin unit tests" >> $L
bash $B/pb.sh >> $L 2>&1

echo "== 2 gateway tests + release build" >> $L
mkdir -p $B/gw-src5 && tar xzf $B/gw-src.tgz -C $B/gw-src5
( cd $B/gw-src5/zkas-payment-gateway && export CARGO_TARGET_DIR=$B/gw-target
  flock /root/zkas/HEAVY.lock nice -n 19 cargo test -j 3 --workspace 2>&1 | grep -E "test result|panicked|^error|FAILED"
  flock /root/zkas/HEAVY.lock nice -n 19 cargo build -j 3 --release -p zkas-gateway 2>&1 | tail -1 ) >> $L 2>&1

echo "== 3 repack" >> $L
P=$B/work/zkas-btcpay-plugin
( cd $P && flock /root/zkas/HEAVY.lock nice -n 19 dotnet build Plugins/Zkas/BTCPayServer.Plugins.Zkas.csproj -c Release 2>&1 | grep -E " error |Build succeeded" | tail -2
  flock /root/zkas/HEAVY.lock nice -n 19 dotnet run -c Release --project submodules/btcpayserver/BTCPayServer.PluginPacker -- $P/Plugins/Zkas/bin/Release/net10.0 BTCPayServer.Plugins.Zkas $B/packages2 2>&1 | tail -1
  cat $B/packages2/BTCPayServer.Plugins.Zkas/*/SHA256SUMS ) >> $L 2>&1

echo "== 4 gateway guard (no state, wallet already paid: must refuse)" >> $L
bash $B/e2e-infra.sh up > /dev/null 2>&1
( source $E/gateway/env
  export ZKAS_GATEWAY_STATE=$E/gateway/never-created.json ZKAS_GATEWAY_LISTEN=127.0.0.1:8791
  timeout 180 $B/gw-target/release/zkas-gateway; echo "guard exit=$?"
  test -e $E/gateway/never-created.json && echo "state file WAS created" || echo "no state file created" ) >> $L 2>&1

echo "== 5 e2e with the repacked plugin installed" >> $L
tmux kill-session -t bpe-btcpay 2>/dev/null; tmux kill-session -t bpe-gateway 2>/dev/null
mkdir -p $E/btcpaydata/Plugins/BTCPayServer.Plugins.Zkas
( cd $E/btcpaydata/Plugins/BTCPayServer.Plugins.Zkas && unzip -o -q $B/packages2/BTCPayServer.Plugins.Zkas/0.1.0/BTCPayServer.Plugins.Zkas.btcpay )
cd $E && E2E_PLUGIN_MODE=installed python3 $B/e2e.py > $E/e2e13.out 2>&1
grep -E "FAIL|SUMMARY|plugin loaded|S2 " $E/e2e13.out | cut -c1-200 >> $L
echo VERIFY_DONE >> $L

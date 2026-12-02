#!/bin/bash
# Memo in the payment link + unit tests after a clean Debug build of BTCPay (session df69). Deletes nothing.
set -u
B=/root/zkas/btcpay; E=$B/e2e; L=$B/verify2.log
export DOTNET_ROOT=$B/dotnet DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NUGET_PACKAGES=$B/nuget
export PATH=$B/dotnet:$PATH
: > $L
echo "$(date -u +%FT%TZ) work-df69: btcpay plugin: memo link, unit tests, repack, e2e; nice 19 under HEAVY.lock" >> /root/zkas/COORD.log
W=$B/work; tar xzf $B/plugin-src.tgz -C $W
P=$W/zkas-btcpay-plugin
cd $P
echo "== 1 BTCPay Debug build (regenerates static asset manifests)" >> $L
flock /root/zkas/HEAVY.lock nice -n 19 dotnet build submodules/btcpayserver/BTCPayServer/BTCPayServer.csproj -c Debug 2>&1 | grep -E " error |Build succeeded" | tail -2 >> $L
echo "== 2 plugin unit tests" >> $L
flock /root/zkas/HEAVY.lock nice -n 19 dotnet test Tests/BTCPayServer.Plugins.Zkas.Tests.csproj -c Debug > $B/pb-full.log 2>&1; echo "EXIT=$?" >> $L
grep -E "error [A-Z]+[0-9]+|Passed!|Failed!|\[FAIL\]" $B/pb-full.log | grep -v "/ref-btcpay/\|submodules/btcpayserver/" | sort -u | cut -c1-300 | head -20 >> $L
echo "== 3 repack" >> $L
flock /root/zkas/HEAVY.lock nice -n 19 dotnet build Plugins/Zkas/BTCPayServer.Plugins.Zkas.csproj -c Release 2>&1 | grep -E " error |Build succeeded" | tail -2 >> $L
flock /root/zkas/HEAVY.lock nice -n 19 dotnet run -c Release --project submodules/btcpayserver/BTCPayServer.PluginPacker -- $P/Plugins/Zkas/bin/Release/net10.0 BTCPayServer.Plugins.Zkas $B/packages3 2>&1 | tail -1 >> $L
cat $B/packages3/BTCPayServer.Plugins.Zkas/*/SHA256SUMS >> $L
echo "== 4 e2e with the repacked plugin installed" >> $L
tmux kill-session -t bpe-btcpay 2>/dev/null; tmux kill-session -t bpe-gateway 2>/dev/null
( cd $E/btcpaydata/Plugins/BTCPayServer.Plugins.Zkas && unzip -o -q $B/packages3/BTCPayServer.Plugins.Zkas/0.1.0/BTCPayServer.Plugins.Zkas.btcpay )
cd $E && E2E_PLUGIN_MODE=installed python3 $B/e2e.py > $E/e2e14.out 2>&1
grep -E "FAIL|SUMMARY|payment link" $E/e2e14.out | cut -c1-220 >> $L
echo VERIFY2_DONE >> $L

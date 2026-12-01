#!/bin/bash
# ZKAS BTCPay plugin end-to-end environment (session df69). Private devnet only.
#   e2e-infra.sh up       node, walletd, postgres (wallets/gateway/BTCPay are started by e2e.py)
#   e2e-infra.sh down     stops every bpe-* session; deletes nothing
# Ports: node 18710/18711, walletd 8781, gateway 8790, postgres 55433, BTCPay 8795.
set -u
B=/root/zkas/btcpay
E=$B/e2e
R=/root/zkas/rel-node-1012/target/release
# PostgreSQL runs as nobody, who cannot enter /root: binaries and data live under /var/tmp.
PGROOT=/var/tmp/zkas-bpe-pg
PG=$PGROOT/usr/lib/postgresql/14/bin
PGDATA=$PGROOT/data
export LD_LIBRARY_PATH=$PGROOT/usr/lib/x86_64-linux-gnu

if [ "${1:-}" = down ]; then
  for s in bpe-btcpay bpe-gateway bpe-miner bpe-walletd; do tmux kill-session -t $s 2>/dev/null; done
  pkill -f "zkas-miner -s 127.0.0.1:18710" 2>/dev/null
  su nobody -s /bin/bash -c "LD_LIBRARY_PATH=$LD_LIBRARY_PATH $PG/pg_ctl -D $PGDATA stop -m fast" > /dev/null 2>&1
  tmux kill-session -t bpe-pg 2>/dev/null
  if tmux has-session -t bpe-node 2>/dev/null; then tmux send-keys -t bpe-node C-c; sleep 15; tmux kill-session -t bpe-node 2>/dev/null; fi
  echo "$(date -u +%FT%TZ) work-df69: BTCPay plugin e2e stopped (node 18710, walletd 8781, gateway 8790, postgres 55433, BTCPay 8795); data kept in $E." >> /root/zkas/COORD.log
  exit 0
fi

mkdir -p $E/node $E/wallets $E/logs $E/gateway $E/btcpaydata
echo "$(date -u +%FT%TZ) work-df69: BTCPay plugin e2e: fresh devnet node 18710/18711 ($E/node), one 2-thread miner nice 19, walletd 8781, gateway 8790, postgres 55433 (as nobody), BTCPay 8795; about two hours; stop with $B/e2e-infra.sh down." >> /root/zkas/COORD.log

tmux has-session -t bpe-node 2>/dev/null || tmux new-session -d -s bpe-node "nice -n 19 $R/kaspad --devnet --appdir=$E/node --rpclisten=127.0.0.1:18710 --listen=127.0.0.1:18711 --utxoindex --enable-unsynced-mining --nodnsseed --disable-upnp > $E/logs/node.log 2>&1"
sleep 20
tmux has-session -t bpe-walletd 2>/dev/null || tmux new-session -d -s bpe-walletd "nice -n 19 $B/wd-target/release/zkas-walletd --network devnet --rpc-server 127.0.0.1:18710 --listen 127.0.0.1:8781 --wallet-dir $E/wallets --no-auto-consolidate --proof-threads 2 > $E/logs/walletd.log 2>&1"

# PostgreSQL refuses to run as root: a private cluster owned by nobody.
if [ ! -x $PG/postgres ]; then mkdir -p $PGROOT && cp -a $B/pg/usr $PGROOT/ && chown -R nobody:nogroup $PGROOT; fi
if [ ! -f $PGDATA/PG_VERSION ]; then
  mkdir -p $PGDATA && chown nobody:nogroup $PGDATA && chmod 700 $PGDATA
  su nobody -s /bin/bash -c "LD_LIBRARY_PATH=$LD_LIBRARY_PATH $PG/initdb -D $PGDATA -U btcpay --auth=trust" > $E/logs/initdb.log 2>&1
fi
tmux has-session -t bpe-pg 2>/dev/null || tmux new-session -d -s bpe-pg "su nobody -s /bin/bash -c 'LD_LIBRARY_PATH=$LD_LIBRARY_PATH nice -n 19 $PG/postgres -D $PGDATA -p 55433 -k /tmp -c listen_addresses=127.0.0.1' > $E/logs/pg.log 2>&1"
sleep 5
tmux ls | grep bpe-
curl -s -m 5 127.0.0.1:8781/api/status | head -c 200; echo

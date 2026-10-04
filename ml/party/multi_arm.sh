#!/usr/bin/env bash
#
# One learner across the whole fleet, then one evaluation per body.
#
#   multi_arm.sh <name> <steps> <pretrain-batch>
#
# arm.sh owns one shard. This owns all eight: the same reward is set and read
# back on every one of them before anything trains, because a fleet-wide run
# with one shard on a stale reward does not fail -- an eighth of its experience
# is simply scored by a different game.
#
# Evaluation afterwards is a different shape of parallelism. Training wants every
# shard feeding one model; evaluation wants the one model in seven bodies at
# once, a body per shard, each against its own fifteen foes.
set -u
cd "$(dirname "$0")"

NAME=$1; STEPS=$2; PRETRAIN=$3
REPO=/c/localdocs/ServUO-pub57
# MLREPO: where ml/ is run from -- a git worktree of an older protocol, when the
# experiment is the protocol itself. The venv stays the tree's.
MLREPO=${MLREPO:-$REPO}; export MLREPO
PY=$REPO/ml/.venv/Scripts/python.exe
KITS=${KITS:-"Halberd Katana Fencer Macer Axe Archer Mage"}
# Env slots per shard. The lab runs CombatLab.Concurrency=60 trials at once
# and a self-play trial is two agents, so a half-self-play batch can have a
# hundred agents up against 60 slots -- and an agent with no slot is told to
# hold (env.py _dispatch) until one frees, which its opponent then farms. Every
# mixed run before t-any-open3 trained with 60. 120 covers the worst case;
# pair it with --n-steps 128 in EXTRA to keep the rollout the same size.
NUM_ENVS=${NUM_ENVS:-60}
WANT="skip=5 win=1 loss=-1 draw=-0.75 speed=0 shaping=1 stepcost=0 motion=0"

lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }
lab_port() { [ "$1" = 1 ] && echo 2595 || echo "$((2610 + $1))"; }
say() { printf '\n=== %s\n' "$*"; }

PORTS=""
for i in 1 2 3 4 5 6 7 8; do
    s="bash $(lab_dir $i)/Scripts/Custom/Combat/lab.sh"
    $s say set fast max >/dev/null 2>&1
    for kv in "rlskip 5" "rlwin 1.0" "rlloss -1.0" "rldraw -0.75" "rlspeed 0.0" "rlshaping 1.0" "rlstepcost 0.0" "rlmotion 0"; do
        $s say set $kv >/dev/null 2>&1
    done
    got=$($s say set rlreward 2>/dev/null | grep -o 'skip=.*' | tail -1)
    [ "$got" = "$WANT" ] || { echo "lab$i: reward is '$got', wanted '$WANT'" >&2; exit 3; }
    PORTS="$PORTS${PORTS:+,}$(lab_port $i)"
done
echo "reward verified on all eight shards; ports $PORTS"

say "train $NAME: $STEPS steps, one learner, eight shards"
mkdir -p "$MLREPO/ml/runs/$NAME"
( cd "$MLREPO" && "$PY" -u ml/train_ppo.py --out "ml/runs/$NAME" --steps "$STEPS" --num-envs "$NUM_ENVS" \
      --ports "$PORTS" --gamma 0.999 --seed "${SEED:-0}" ${NET_ARCH:+--net-arch "$NET_ARCH"} \
      ${INIT:+--init "$INIT"} ${WARMUP:+--critic-warmup "$WARMUP"} ${EXTRA:-} ) > "train-$NAME.out" 2>&1 &
TRAIN=$!

# Every shard needs trials before the learner's first step: the env blocks on
# each bridge in turn, so one empty shard stalls all eight.
sleep 10
for i in 1 2 3 4 5 6 7 8; do
    bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" say batch "Config/$PRETRAIN" 2>&1 | tail -1
done
wait $TRAIN
grep -E "^steps" "train-$NAME.out" | tail -2
grep -E "Traceback|Error" "train-$NAME.out" | head -3

for i in 1 2 3 4 5 6 7 8; do
    bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" say abort >/dev/null 2>&1
done
sleep 5
[ -f "$MLREPO/ml/runs/$NAME/model.zip" ] || { echo "no model written" >&2; exit 1; }

say "evaluate $NAME: one body per shard"
# Eight shards, so more than eight bodies go in rounds: a shard takes one client.
i=0; pids=""
for k in $KITS; do
    i=$((i + 1))
    LAB=$(lab_dir $i) PORT=$(lab_port $i) STEPS=600000 \
        bash eval_arm.sh "$NAME" "CombatLab${k}EvalAll.txt" > "eval-$NAME-$k.out" 2>&1 &
    pids="$pids $!"
    if [ "$i" = 8 ]; then
        for p in $pids; do wait "$p"; done
        i=0; pids=""
    fi
done
for p in $pids; do wait "$p"; done
for k in $KITS; do printf '%-8s %s\n' "$k" "$(grep -o 'wins: .*' "eval-$NAME-$k.out" | tail -1)"; done

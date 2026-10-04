#!/usr/bin/env bash
#
# The regional pack sets for the protocol 19 fleet: eight packs a lab, the
# live shard's density, on stations in one region each -- Britain's roads
# (the live packs' own), the Britain-Trinsic road south of the city, Yew's
# forest roads, the road below Minoc, the plain east of Cove, Vesper's west
# bank, the jungle outside Trinsic's north-west gate, the mainland across
# from Skara Brae. The stations are open ground the live world already
# fights on (Logs/RlWorld/fights.csv, binned) or road points read off the
# rendered maps (Logs/MapPatch/region_*.png); RlRanger nudges a station
# that is not open ground within twelve tiles and says so in the boot log.
#
# Three roster deals (a, b, c), so the stages see different companies on
# the same ground: bows, mages and healers on both sides in every deal,
# since the heal-ally verbs need casters with squadmates to mend.
#
#   source packs19.sh; packs REGION DEAL      prints Pack1..Pack8 lines

stations() {
    case $1 in
        britain)   echo "1380,1710 1300,1720 1220,1680 1260,1620 1298,1551 1344,1520 1400,1520 1436,1550 1436,1640 1172,1632 1212,1700 1232,1690" ;;
        britsouth) echo "1380,1940 1420,1980 1460,1940 1500,2020 1420,2020 1380,2020 1460,1980 1340,1960" ;;
        yew)       echo "600,920 640,880 680,840 720,800 560,1040 600,1120 660,1160 480,1000 640,960 700,900" ;;
        minoc)     echo "2540,620 2580,660 2600,700 2640,690 2560,580 2520,660 2620,640 2600,600" ;;
        cove)      echo "2320,1120 2360,1160 2400,1200 2320,1240 2280,1280 2380,1100 2440,1240 2300,1200" ;;
        vesper)    echo "2720,760 2740,820 2700,900 2720,960 2760,1000 2700,1020 2680,840 2760,720" ;;
        trinsic)   echo "1720,2600 1760,2640 1740,2700 1780,2740 1720,2760 1800,2680 1720,2640 1700,2660" ;;
        skara)     echo "720,2160 740,2240 760,2300 740,2340 770,2370 780,2200 760,2120 740,2260" ;;
        *) echo "packs19: unknown region $1" >&2; return 1 ;;
    esac
}

# The companies. Index into this by the deal.
roster() {
    case $1 in
        1)  echo "Orc warband:Orc*4+OrcishMage*2+OrcishLord*2" ;;
        2)  echo "Orc bowmen:Orc*2+OrcishMage*3+OrcishLord" ;;
        3)  echo "Ratmen raiders:Ratman*4+RatmanMage*2+RatmanArcher*2" ;;
        4)  echo "Ratmen skirmishers:RatmanArcher*4+Ratman*2+RatmanMage*2" ;;
        5)  echo "Ettin camp:Ettin*3+Ogre*4+OgreLord" ;;
        6)  echo "Ogre band:Ogre*3+Ettin*2+OgreLord" ;;
        7)  echo "Bone company:Skeleton*3+SkeletalMage*2+Zombie*2+BoneKnight" ;;
        8)  echo "Lich court:Lich+SkeletalMage*3+BoneKnight*2+Zombie*2" ;;
        9)  echo "Lizard scouts:Lizardman*6" ;;
        10) echo "Lizard warband:Lizardman*4+Ratman*2" ;;
        11) echo "Grey company:warrior-mid*2+archer-mid+healer-mid" ;;
        12) echo "Grey bowmen:archer-mid*3+warrior-mid+healer-mid" ;;
        13) echo "Silver hand:warrior-high*2+archer-high*2+mage-high+healer-high" ;;
        14) echo "Silver bowmen:archer-high*3+warrior-high+healer-high" ;;
        15) echo "Wardens:warrior-high+archer-high*2+mage-high" ;;
        16) echo "Foresters:archer-mid*2+warrior-mid*2+healer-mid" ;;
        17) echo "Brigand gang:Brigand*4+EvilMage*2" ;;
        18) echo "Dark circle:EvilMage*3+EvilMageLord+Brigand*2" ;;
        19) echo "Troll band:Troll*3+Ogre*2" ;;
        20) echo "Harpy flock:Harpy*5" ;;
    esac
}

deal() {
    case $1 in
        a) echo "1 3 5 7 9 11 13 16" ;;
        b) echo "2 4 6 8 10 12 14 17" ;;
        c) echo "1 4 19 8 10 11 15 18" ;;
        *) echo "packs19: unknown deal $1" >&2; return 1 ;;
    esac
}

# packs REGION DEAL: eight packs, each on three or four of the region's
# stations, the walk rotated a station per pack so the routes cross.
packs() {
    local region=$1 d=$2
    local st n i k idx line
    read -r -a st <<< "$(stations "$region")" || return 1
    n=${#st[@]}
    i=0
    for k in $(deal "$d"); do
        i=$((i + 1))
        line=""
        for idx in $((i - 1)) $((i + 1)) $((i + 3)) $((i + 5)); do
            line="$line${line:+;}${st[$((idx % n))]}"
        done
        # Every other pack the same route backwards, out of step with the rest.
        if [ $((i % 2)) = 0 ]; then
            line=$(echo "$line" | tr ';' '\n' | tac | tr '\n' ';' | sed 's/;$//')
        fi
        echo "Pack$i=$(roster "$k"):$line"
    done
    echo "PackRespawnSeconds=90"
}

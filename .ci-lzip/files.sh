set -eu
mkdir -p /tmp/lz; cd /tmp/lz
R=$GITHUB_WORKSPACE
tar -C "$R" -cf /tmp/a.tar src/SharpCompress docs
lzip -c /tmp/a.tar > single.tar.lz
lzip -b 100000 -c /tmp/a.tar > lzip-b.tar.lz
plzip -B 100000 -c /tmp/a.tar > plzip.tar.lz
(cd "$R" && tarlz --no-solid -cf /tmp/lz/tarlz-nosolid.tar.lz src/SharpCompress docs)
(cd "$R" && tarlz -cf /tmp/lz/tarlz.tar.lz src/SharpCompress docs)
cat single.tar.lz > padded.tar.lz; head -c 1000 /dev/zero >> padded.tar.lz
printf 'one\n' | lzip -c > cat.lz; : | lzip -c >> cat.lz; printf 'two\n' | lzip -c >> cat.lz
for f in *.lz; do lzip -dc "$f" | sha256sum > "$f.sha"; echo "$f members=$(lzip -lv "$f" | awk 'NR==2{print $NF}')"; lzip -lv "$f" | tail -n 2; done

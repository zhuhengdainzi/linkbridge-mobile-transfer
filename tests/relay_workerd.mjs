import { Miniflare } from "miniflare";
import { readFile } from "node:fs/promises";
const mf = new Miniflare({
  modules:true, script: await readFile(process.argv[2],"utf8"),
  compatibilityDate:"2026-07-01", port:17781,host:"127.0.0.1",
  bindings:{ENROLLMENT:"local-test-activation-not-production"},
  durableObjects:{ ROOMS:{className:"RelayRoom",useSQLite:true},
    REGISTRY:{className:"RelayRegistry",useSQLite:true} }
});
console.log((await mf.ready).toString());
await new Promise(resolve=>process.on("SIGTERM",resolve));
await mf.dispose();

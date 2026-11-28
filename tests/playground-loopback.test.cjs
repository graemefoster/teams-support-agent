const assert = require("node:assert/strict");
const { once } = require("node:events");
const http = require("node:http");
const { test } = require("node:test");
require("../scripts/playground-loopback.cjs");

for (const callback of [false, true]) {
  test(`Playground-style TCP listener stays on loopback (callback=${callback})`, async () => {
    const server = http.createServer((_, response) => response.end("local reply"));
    try {
      const listening = once(server, "listening");
      if (callback) server.listen(0, () => {});
      else server.listen(0);
      await listening;
      const address = server.address();
      assert.equal(address.address, "127.0.0.1");
      const response = await fetch(`http://127.0.0.1:${address.port}`);
      assert.equal(await response.text(), "local reply");
    } finally {
      await new Promise(resolve => server.close(resolve));
    }
  });
}

import test from "node:test";
import assert from "node:assert/strict";
import { allowedCompanion, allowedPage, companionPattern } from "./policy.js";

test("only exact HTTPS BBC hostnames are allowed", () => {
  for (const url of ["https://bbc.com/news", "https://www.bbc.com/"]) {
    assert.equal(allowedPage(url), true);
  }
  for (const url of [
    "https://bbc.com.attacker.test/", "https://attackerbbc.com/",
    "http://bbc.com/", "https://example.com/", "https://user:pass@bbc.com/",
    "chrome://settings/", "invalid",
  ]) {
    assert.equal(allowedPage(url), false);
  }
});

test("companion requires HTTPS or the explicit local loopback origin", () => {
  assert.equal(allowedCompanion("https://support.example/"), true);
  assert.equal(allowedCompanion("http://127.0.0.1:3000/"), true);
  assert.equal(allowedCompanion("http://example.com/"), false);
  assert.equal(allowedCompanion("http://localhost:3000/"), false);
});

test("companion permission patterns use the host, not a local port", () => {
  assert.equal(companionPattern("http://127.0.0.1:3111/"), "http://127.0.0.1/*");
  assert.equal(companionPattern("https://support.example/path"), "https://support.example/*");
});

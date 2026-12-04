import assert from "node:assert/strict";
import test from "node:test";
import worker from "./index.js";

const domain = "an.notificacionesbancolombia.com";
const sender = "avisos@" + domain;
const auth = "mx.cloudflare.net; dkim=pass header.d=" + domain + "; dmarc=pass header.from=" + domain;
const alertBody = "Bancolombia: recibiste una transferencia por $29,500.00 de Ana Maria Prueba en tu cuenta *1234 el 3/12/2026 a las 12:09 PM";
const env = {
  BANK_ALERT_RECIPIENT: "bank-alerts@example.test",
  BANK_ALERT_ENDPOINT: "https://example.test/reconciliation/cloudflare/receive/1",
  BANK_ALERT_TOKEN: "synthetic-secret".repeat(3),
};

function fixture({ body = alertBody, headers = [auth], recipient = env.BANK_ALERT_RECIPIENT, from = sender,
  type = "text/plain; charset=UTF-8", id = "<alert-one@example.test>" } = {}) {
  const mime = [
    ...headers.map(value => "Authentication-Results: " + value),
    "From: " + from,
    "Message-ID: " + id,
    "Subject: Aviso",
    "MIME-Version: 1.0",
    "Content-Type: " + type,
    "",
    body,
  ].join("\r\n");
  const raw = new TextEncoder().encode(mime);
  return {
    to: recipient,
    raw: new Blob([raw]).stream(),
    rawSize: raw.byteLength,
    setReject(reason) { this.rejected = reason; },
  };
}

test("passes the authenticated alert to the configured tenant endpoint", async context => {
  const fetch = context.mock.method(globalThis, "fetch", async () => new Response(null, { status: 204 }));
  const message = fixture({ headers: [auth, "other.mx; dmarc=fail"] });
  await worker.email(message, env);
  assert.equal(message.rejected, undefined);
  assert.equal(fetch.mock.callCount(), 1);
  const [url, request] = fetch.mock.calls[0].arguments;
  assert.equal(url.href, env.BANK_ALERT_ENDPOINT);
  assert.equal(request.headers.Authorization, "Bearer " + env.BANK_ALERT_TOKEN);
  assert.deepEqual(JSON.parse(request.body), { messageId: "<alert-one@example.test>", sender, text: alertBody + "\n" });
});

test("never accepts a copied authentication result lower in the header", async context => {
  const fetch = context.mock.method(globalThis, "fetch");
  for (const headers of [
    ["other.mx; dmarc=pass", auth],
    ["mx.cloudflare.net; dmarc=fail", auth],
    ["mx.cloudflare.net; dkim=pass header.d=unrelated.example; dmarc=pass header.from=" + domain, auth],
  ]) {
    const message = fixture({ headers });
    await worker.email(message, env);
    assert.match(message.rejected, /could not be authenticated/);
  }
  assert.equal(fetch.mock.callCount(), 0);
});

test("ignores a security code from the same sender and rejects unsupported recipients and senders", async context => {
  const fetch = context.mock.method(globalThis, "fetch");
  await worker.email(fixture({ body: "Bancolombia: tu código de seguridad es 123456." }), env);
  for (const message of [fixture({ recipient: "other@example.test" }), fixture({ from: "alerts@example.test" }), fixture({ id: "missing" })]) {
    await worker.email(message, env);
    assert.ok(message.rejected);
  }
  assert.equal(fetch.mock.callCount(), 0);
});

test("preserves an HTML-only alert and leaves temporary delivery failures retryable", async context => {
  const fetch = context.mock.method(globalThis, "fetch", async () => new Response(null, { status: 503 }));
  const html = "<p>" + alertBody.replace("recibiste", "<b>recibiste</b>") + "</p>";
  const message = fixture({ type: "text/html; charset=UTF-8", body: html });
  await assert.rejects(worker.email(message, env), /HTTP 503/);
  assert.equal(message.rejected, undefined);
  assert.equal(JSON.parse(fetch.mock.calls[0].arguments[1].body).html?.trim(), html);
});

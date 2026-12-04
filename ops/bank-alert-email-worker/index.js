import PostalMime from "postal-mime";

const bankDomains = new Set([
  "an.notificacionesbancolombia.com",
  "ayn.notificacionesbancolombia.com",
]);
const bankAlert = /\bBancolombia:\s*(?:[^:,$]{1,100},\s*)?recibiste\s+(?:una\s+transferencia|un\s+pago)\b/i;

function authenticatedByCloudflare(header, domain) {
  const value = header?.replace(/\([^()\\]*\)/g, " ").toLowerCase();
  if (!value || /[()"\\]/.test(value)) return false;

  const [service, ...results] = value.split(";").map(part => part.trim());
  if (!/^mx\.cloudflare\.net(?:\s+1)?$/.test(service)) return false;

  const matchingDmarc = results.some(result =>
    /^dmarc\s*=\s*pass(?:\s|$)/.test(result) &&
    result.match(/(?:^|\s)header\.from\s*=\s*([a-z0-9.-]+)(?=\s|$)/)?.[1] === domain);
  const matchingDkim = results.some(result =>
    /^dkim\s*=\s*pass(?:\s|$)/.test(result) &&
    result.match(/(?:^|\s)header\.d\s*=\s*([a-z0-9.-]+)(?=\s|$)/)?.[1] === domain);
  return matchingDmarc && matchingDkim;
}

export default {
  async email(message, env) {
    if (!env.BANK_ALERT_RECIPIENT || !env.BANK_ALERT_ENDPOINT || (env.BANK_ALERT_TOKEN?.length ?? 0) < 32) {
      throw new Error("Bank alert destination is not configured");
    }
    if (message.to.toLowerCase() !== env.BANK_ALERT_RECIPIENT.toLowerCase() || message.rawSize > 1_048_576) {
      message.setReject("Email is outside the scope of this route");
      return;
    }

    const parsed = await PostalMime.parse(message.raw, { maxNestingDepth: 15, maxHeadersSize: 65_536, rfc822Attachments: true });
    const sender = parsed.from?.address?.trim().toLowerCase();
    const domain = sender?.split("@").at(-1);
    const authHeader = parsed.headers.find(header => header.key === "authentication-results");
    if (!bankDomains.has(domain) || parsed.headers.filter(header => header.key === "from").length !== 1 ||
        !authenticatedByCloudflare(authHeader?.value, domain)) {
      message.setReject("Bank sender could not be authenticated");
      return;
    }

    const messageId = parsed.messageId?.trim();
    if (!messageId || messageId.length > 512 || !/^<[^<>\s]+>$/.test(messageId)) {
      message.setReject("Email is missing a valid Message-ID");
      return;
    }

    const text = parsed.text?.length <= 200_000 ? parsed.text : undefined;
    const html = parsed.html?.length <= 200_000 ? parsed.html : undefined;
    const textMatches = bankAlert.test(text ?? "");
    const htmlMatches = bankAlert.test(html?.replace(/<[^>]*>/g, " ").replace(/&nbsp;|&#160;/gi, " ") ?? "");
    if (!textMatches && !htmlMatches) return;

    const endpoint = new URL(env.BANK_ALERT_ENDPOINT);
    if (endpoint.protocol !== "https:") throw new Error("Bank alert endpoint requires HTTPS");
    const response = await fetch(endpoint, {
      method: "POST",
      redirect: "error",
      signal: AbortSignal.timeout(10_000),
      headers: {
        "Authorization": "Bearer " + env.BANK_ALERT_TOKEN,
        "Content-Type": "application/json",
      },
      body: JSON.stringify({
        messageId,
        sender,
        text: textMatches ? text : undefined,
        html: htmlMatches ? html : undefined,
      }),
    });
    if (response.status !== 204) throw new Error("Bank alert endpoint rejected delivery with HTTP " + response.status);
  },
};

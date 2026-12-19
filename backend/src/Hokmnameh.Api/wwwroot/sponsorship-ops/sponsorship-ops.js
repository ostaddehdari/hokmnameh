"use strict";

const byId = id => document.getElementById(id);
const apiBase = new URL("/hokmnameh/api/v1/", location.origin);
const operatorBase = "operator/sponsorship/";
const numberFormat = new Intl.NumberFormat("fa-IR");
const timeFormat = new Intl.DateTimeFormat("fa-IR", { dateStyle: "short", timeStyle: "short" });
let accessToken = null;
let challenge = null;
let generation = 0;
let busy = false;
const roles = {
  Operator: { label: "مسئول کمپین و تورنمنت", actions: ["campaign", "tournament", "publish", "withdraw"] },
  Reviewer: { label: "بازبین مستقل", actions: ["approve", "review"] },
  Attestor: { label: "مسئول احراز شرایط", actions: ["eligibility"] }
};

const errors = {
  400: "مقادیر فرم معتبر نیستند.",
  401: "نشست معتبر نیست. دوباره وارد شوید.",
  403: "این حساب اجازهٔ انجام عملیات را ندارد.",
  404: "رکورد یا مسیر درخواست‌شده در دسترس نیست.",
  409: "عملیات با نسخه یا وضعیت فعلی رکورد سازگار نیست.",
  429: "درخواست‌ها زیاد است. دوباره تلاش کنید."
};

function status(message, error = false) {
  byId("status").textContent = message;
  byId("status").classList.toggle("error", error);
}

function showSession(active) {
  byId("operator").hidden = !active;
  byId("session-actions").hidden = !active;
  byId("sign-in").hidden = active;
  if (!active) {
    byId("role").textContent = "";
    challenge = null;
    byId("verify-otp").reset();
    byId("verify-otp").hidden = true;
    byId("campaigns").replaceChildren();
    byId("tournaments").replaceChildren();
    byId("operate").reset();
    prepareForm();
  }
}

async function request(path, method = "GET", data, token = accessToken) {
  const headers = { Accept: "application/json" };
  if (token) headers.Authorization = "Bearer " + token;
  if (data !== undefined) headers["Content-Type"] = "application/json";
  const response = await fetch(new URL(path, apiBase), {
    method, headers, body: data === undefined ? undefined : JSON.stringify(data),
    cache: "no-store", credentials: "omit", redirect: "error", signal: AbortSignal.timeout(15000)
  });
  if (!response.ok) {
    if (response.status === 401 && token && token === accessToken) {
      accessToken = null;
      generation++;
      showSession(false);
    }
    throw new Error(errors[response.status] || "پاسخ سرور در دسترس نیست.");
  }
  return response.status === 204 ? undefined : await response.json();
}

async function action(callback) {
  if (busy) return;
  busy = true;
  const buttons = Array.from(document.querySelectorAll("button"));
  buttons.forEach(button => { button.disabled = true; });
  try {
    await callback();
  } catch (error) {
    status(error instanceof Error && Object.values(errors).includes(error.message)
      ? error.message : "عملیات انجام نشد. وضعیت و اتصال را بررسی کنید.", true);
  } finally {
    busy = false;
    buttons.forEach(button => { button.disabled = false; });
  }
}

const asciiDigits = value => String(value)
  .replace(/[۰-۹]/g, character => String(character.charCodeAt(0) - 0x06F0))
  .replace(/[٠-٩]/g, character => String(character.charCodeAt(0) - 0x0660));

byId("request-otp").addEventListener("submit", event => {
  event.preventDefault();
  action(async () => {
    const phone = asciiDigits(new FormData(byId("request-otp")).get("phone")).trim();
    challenge = await request("identity/phone/request", "POST", { phone }, null);
    byId("verify-otp").hidden = false;
    byId("verify-otp").elements.code.focus();
    status("کد ارسال شد.");
  });
});

byId("verify-otp").addEventListener("submit", event => {
  event.preventDefault();
  action(async () => {
    if (!challenge) return;
    const input = byId("verify-otp").elements.code;
    const code = asciiDigits(input.value);
    input.value = "";
    const verified = await request("identity/phone/verify", "POST",
      { challengeId: challenge.challengeId, phone: challenge.phone, code }, null);
    if (typeof verified?.accessToken !== "string" || !verified.accessToken) throw new Error();
    challenge = null;
    byId("verify-otp").hidden = true;
    let role;
    try {
      const authority = await request(operatorBase + "me", "GET", undefined, verified.accessToken);
      role = Object.hasOwn(roles, authority?.role) ? roles[authority.role] : null;
      if (!role) throw new Error(errors[403]);
    } catch (error) {
      await request("identity/logout", "POST", undefined, verified.accessToken).catch(() => {});
      throw error;
    }
    accessToken = verified.accessToken;
    generation++;
    byId("request-otp").reset();
    showSession(true);
    byId("role").textContent = role.label;
    for (const option of byId("operation").options)
      option.hidden = option.disabled = !role.actions.includes(option.value);
    byId("operation").value = role.actions[0];
    prepareForm();
    await refreshLists();
  });
});

byId("logout").addEventListener("click", () => action(async () => {
  const token = accessToken;
  accessToken = null;
  generation++;
  showSession(false);
  if (token) await request("identity/logout", "POST", undefined, token);
  status("از حساب خارج شدید.");
}));
byId("refresh").addEventListener("click", () => action(refreshLists));

function number(value) {
  return typeof value === "number" && Number.isFinite(value) ? numberFormat.format(value) : "—";
}
function time(value) {
  const parsed = new Date(value);
  return value && Number.isFinite(parsed.getTime()) ? timeFormat.format(parsed) : "—";
}
function money(value, currency) {
  return number(value) + (currency ? " " + currency : "");
}

function drawRows(target, response, columns, cellsFor) {
  const rows = Array.isArray(response) ? response : response?.items;
  const table = byId(target);
  table.replaceChildren();
  if (!Array.isArray(rows) || rows.length === 0) {
    const first = table.insertRow().insertCell();
    first.colSpan = columns;
    first.textContent = "رکوردی برای نمایش وجود ندارد.";
    return;
  }
  for (const item of rows) {
    if (!item || !item.terms || !item.terms.key) continue;
    const row = table.insertRow();
    const name = row.insertCell();
    name.textContent = item.terms.name || "—";
    const key = document.createElement("small");
    key.textContent = item.terms.key.id;
    name.append(key);
    for (const value of cellsFor(item)) row.insertCell().textContent = value;
  }
}

async function refreshLists() {
  const current = generation;
  const replies = await Promise.allSettled([
    request(operatorBase + "campaigns"), request(operatorBase + "tournaments")
  ]);
  if (current !== generation || !accessToken) return;
  const [campaigns, tournaments] = replies;
  if (campaigns.status === "fulfilled")
    drawRows("campaigns", campaigns.value, 7, ({ terms, allocatedBudgetMinor, approved, publishedEvents, registeredPlayers }) => [
      number(terms.key.revision), time(terms.startsAt) + " تا " + time(terms.endsAt),
      money(terms.budgetMinor, terms.currency), money(allocatedBudgetMinor, terms.currency),
      (approved ? "تأیید" : "پیش‌نویس") + " / " + number(publishedEvents), number(registeredPlayers)
    ]);
  if (tournaments.status === "fulfilled")
    drawRows("tournaments", tournaments.value, 7, ({ terms, reviewApproved, withdrawn, published, registeredPlayers, currency }) => [
      number(terms.key.revision), terms.jurisdiction || "—", time(terms.startsAt),
      number(registeredPlayers) + " / " + number(terms.capacity), money(terms.allocatedBudgetMinor, currency),
      withdrawn ? "لغو انتشار" : published ? "منتشرشده" : reviewApproved ? "بررسی‌شده" : "پیش‌نویس"
    ]);
  if (campaigns.status === "rejected" || tournaments.status === "rejected") {
    status("دسترسی به یک یا هر دو فهرست برقرار نشد. مجوز عملیات در سرور بررسی می‌شود.", true);
  } else status("فهرست‌ها به‌روز شدند.");
}

const field = (name, label, type, optional = false) => ({ name, label, type, optional });
const uuid = (name, label) => field(name, label, "uuid");
const integer = (name, label) => field(name, label, "number");
const stamp = (name, label) => field(name, label, "datetime-local");
const value = (name, label) => field(name, label, "text");
const baseFields = [uuid("id", "شناسه رکورد (UUID)"), integer("revision", "نسخهٔ رکورد")];

const operations = {
  campaign: { resource: "campaigns", method: "PUT", fields: [
    value("name", "نام کمپین"), stamp("startsAt", "شروع"), stamp("endsAt", "پایان"),
    integer("budgetMinor", "بودجه"), value("currency", "کد ارز") ] },
  approve: { resource: "campaigns", method: "POST", suffix: "approval", fields: [] },
  tournament: { resource: "tournaments", method: "PUT", fields: [
    uuid("campaignId", "شناسه کمپین"), integer("campaignRevision", "نسخه کمپین"), value("name", "نام تورنمنت"),
    value("jurisdiction", "حوزهٔ حقوقی"), stamp("opensAt", "شروع ثبت‌نام"), stamp("closesAt", "پایان ثبت‌نام"),
    stamp("startsAt", "شروع مسابقات"), stamp("endsAt", "پایان مسابقات"), integer("capacity", "ظرفیت"),
    integer("minimumLevel", "حداقل سطح"), integer("minimumFairPlayCredit", "حداقل اعتبار رفتاری"),
    integer("allocatedBudgetMinor", "بودجه تخصیصی"), field("proposedPrizePlanSha256", "خلاصه SHA-256 طرح جایزه", "digest", true) ] },
  review: { resource: "tournaments", method: "POST", suffix: "jurisdiction-review", fields: [
    value("jurisdiction", "حوزهٔ حقوقی"), field("evidenceSha256", "خلاصه SHA-256 مستند خصوصی", "digest"),
    field("approved", "نتیجهٔ بررسی", "boolean"), stamp("validUntil", "انقضای بررسی") ] },
  publish: { resource: "tournaments", method: "POST", suffix: "publish", fields: [] },
  withdraw: { resource: "tournaments", method: "POST", suffix: "withdraw", fields: [] },
  eligibility: { resource: "tournaments", method: "POST", suffix: "eligibility", fields: [
    uuid("evidenceId", "شناسه شاهد"), uuid("accountId", "شناسه حساب"), value("jurisdiction", "حوزهٔ حقوقی"),
    stamp("expiresAt", "انقضای احراز"), field("ageEligible", "شرط سن", "boolean"),
    field("regionEligible", "شرط منطقه", "boolean") ] }
};

function prepareForm() {
  const spec = operations[byId("operation").value];
  const area = byId("operation-fields");
  area.replaceChildren();
  for (const entry of [...baseFields, ...spec.fields]) {
    const label = document.createElement("label");
    label.textContent = entry.label;
    const input = document.createElement(entry.type === "boolean" ? "select" : "input");
    input.name = entry.name;
    input.required = !entry.optional;
    if (entry.type === "boolean") {
      input.append(new Option("انتخاب کنید", ""), new Option("تأیید", "true"), new Option("رد", "false"));
    } else {
      input.type = ["uuid", "digest"].includes(entry.type) ? "text" : entry.type;
      if (entry.type !== "text") input.dir = "ltr";
      if (entry.type === "uuid") input.pattern = "[0-9A-Fa-f]{8}\\-[0-9A-Fa-f]{4}\\-[0-9A-Fa-f]{4}\\-[0-9A-Fa-f]{4}\\-[0-9A-Fa-f]{12}";
      if (entry.type === "digest") input.pattern = "[0-9A-Fa-f]{64}";
      if (entry.type === "number") {
        input.step = "1";
        input.min = entry.name === "revision" ? "1" : "0";
        input.max = String(Number.MAX_SAFE_INTEGER);
      }
      if (entry.type === "text") input.maxLength = 100;
    }
    label.append(input);
    area.append(label);
  }
}

function readValue(raw, entry) {
  const text = String(raw ?? "").trim();
  if (!text && entry.optional) return undefined;
  if (entry.type === "number") {
    const parsed = Number(text);
    if (!text || !Number.isSafeInteger(parsed) || parsed < 0) throw new Error(errors[400]);
    return parsed;
  }
  if (entry.type === "datetime-local") {
    const parsed = new Date(text);
    if (!Number.isFinite(parsed.getTime())) throw new Error(errors[400]);
    return parsed.toISOString();
  }
  if (entry.type === "boolean") return text === "true";
  return entry.type === "digest" ? text.toLowerCase() : text;
}

byId("operation").addEventListener("change", prepareForm);
byId("operate").addEventListener("submit", event => {
  event.preventDefault();
  action(async () => {
    if (!accessToken) return;
    const captured = new FormData(byId("operate"));
    const spec = operations[captured.get("operation")];
    const id = readValue(captured.get("id"), baseFields[0]);
    const revision = readValue(captured.get("revision"), baseFields[1]);
    const path = operatorBase + spec.resource + "/" + encodeURIComponent(id) + "/" + revision +
      (spec.suffix ? "/" + spec.suffix : "");
    const body = spec.fields.length ? Object.fromEntries(spec.fields
      .map(entry => [entry.name, readValue(captured.get(entry.name), entry)])) : undefined;
    if (spec.suffix === "withdraw" && !window.confirm("انتشار این نسخه لغو شود؟")) return;
    await request(path, spec.method, body);
    await refreshLists();
    if (accessToken && !byId("status").classList.contains("error")) status("عملیات ثبت شد و فهرست‌ها به‌روز شدند.");
  });
});
prepareForm();

// Pure analysis of complete, caller-paginated Data Gateway rows. No I/O.
// Money stays in BigInt cents until JSON serialization. A successful result
// validates the supplied rows; the caller must separately verify pagination.

const colombiaDate = new Intl.DateTimeFormat("en-CA", {
  timeZone: "America/Bogota", year: "numeric", month: "2-digit", day: "2-digit",
});

function decimal(value, scale, label) {
  if (typeof value === "number" && (!Number.isFinite(value) || Math.abs(value) > Number.MAX_SAFE_INTEGER))
    throw new Error(`Invalid ${label}`);
  if (typeof value !== "string" && typeof value !== "number") throw new Error(`Missing ${label}`);
  const match = /^(-?)(\d+)(?:\.(\d+))?$/.exec(String(value));
  if (!match || (match[3]?.length ?? 0) > scale) throw new Error(`Invalid ${label}`);
  const units = BigInt(match[2]) * (10n ** BigInt(scale))
    + BigInt((match[3] ?? "").padEnd(scale, "0") || "0");
  return match[1] ? -units : units;
}

function id(value, label) {
  const result = decimal(value, 0, label);
  if (result <= 0n) throw new Error(`Invalid ${label}`);
  return result.toString();
}

function instant(value, label) {
  let text = value;
  // Gateway dates are JSON-serialized inside a string cell.
  if (typeof text === "string" && text.startsWith('"')) {
    try { text = JSON.parse(text); } catch { throw new Error(`Invalid ${label}`); }
  }
  if (typeof text !== "string" || !/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})$/.test(text))
    throw new Error(`Invalid ${label}; an ISO instant with timezone is required`);
  const result = Date.parse(text);
  if (!Number.isFinite(result)) throw new Error(`Invalid ${label}`);
  return result;
}

function boolean(value, label) {
  if (value === true || value === "true") return true;
  if (value === false || value === "false") return false;
  throw new Error(`Invalid ${label}`);
}

function name(value, label) {
  if (typeof value !== "string" || !value.trim()) throw new Error(`Missing ${label}`);
  return value;
}

function index(rows, label, transform) {
  if (!Array.isArray(rows)) throw new Error(`${label} must be an array`);
  const result = new Map();
  for (const row of rows) {
    if (!row || typeof row !== "object" || Array.isArray(row)) throw new Error(`Invalid ${label} row`);
    const rowId = id(row.id, `${label}.id`);
    if (id(row.tenant_id, `${label}.tenant_id`) !== "1") throw new Error(`Tenant mismatch in ${label} ${rowId}`);
    if (result.has(rowId)) throw new Error(`Duplicate ${label} id ${rowId}`);
    result.set(rowId, { id: rowId, ...transform(row, rowId) });
  }
  return result;
}

function compareIds(a, b) { return BigInt(a) < BigInt(b) ? -1 : BigInt(a) > BigInt(b) ? 1 : 0; }
function cop(cents) {
  const absolute = cents < 0n ? -cents : cents;
  return `${cents < 0n ? "-" : ""}${absolute / 100n}.${(absolute % 100n).toString().padStart(2, "0")}`;
}
function percent(numerator, denominator) {
  if (denominator <= 0n) return 0;
  const scaled = (numerator < 0n ? -numerator : numerator) * 10000n;
  const rounded = scaled / denominator + (2n * (scaled % denominator) >= denominator ? 1n : 0n);
  return Number(numerator < 0n ? -rounded : rounded) / 100;
}
function localDate(timestamp) {
  const parts = Object.fromEntries(colombiaDate.formatToParts(timestamp).map(part => [part.type, part.value]));
  return `${parts.year}-${parts.month}-${parts.day}`;
}

function bucket() {
  return {
    headers: 0, details: 0, subtotal: 0n, vat: 0n, unallocatedVat: 0n,
    storedTotal: 0n, difference: 0n, missingTotals: 0, fallbackLines: 0,
    first: null, last: null, anomalyCount: 0, categories: new Map(),
  };
}

function addHeader(group, header) {
  group.headers++;
  group.details += header.lines.length;
  group.subtotal += header.subtotal;
  group.vat += header.vat;
  group.unallocatedVat += header.unallocatedVat;
  group.fallbackLines += header.lines.filter(line => line.usedFallback).length;
  group.anomalyCount += header.anomalies.length;
  group.first = group.first === null ? header.createdAt : Math.min(group.first, header.createdAt);
  group.last = group.last === null ? header.createdAt : Math.max(group.last, header.createdAt);
  if (header.total === null) group.missingTotals++;
  else {
    group.storedTotal += header.total;
    group.difference += header.total - header.subtotal - header.vat;
  }
  for (const line of header.lines) {
    let category = group.categories.get(line.categoryId);
    if (!category) {
      category = { headers: new Set(), details: 0, subtotal: 0n, vat: 0n };
      group.categories.set(line.categoryId, category);
    }
    category.headers.add(header.id);
    category.details++;
    category.subtotal += line.subtotal;
    category.vat += line.vat;
  }
}

function serializeBucket(group, categories) {
  const total = group.subtotal + group.vat;
  const byCategory = [...categories.values()].map(category => {
    const amounts = group.categories.get(category.id)
      ?? { headers: new Set(), details: 0, subtotal: 0n, vat: 0n };
    return { category, amounts, total: amounts.subtotal + amounts.vat };
  }).sort((a, b) => a.total === b.total ? compareIds(a.category.id, b.category.id) : a.total > b.total ? -1 : 1);
  return {
    complete: group.anomalyCount === 0,
    header_count: group.headers, detail_count: group.details,
    first_expense_at: group.first === null ? null : new Date(group.first).toISOString(),
    last_expense_at: group.last === null ? null : new Date(group.last).toISOString(),
    first_expense_date: group.first === null ? null : localDate(group.first),
    last_expense_date: group.last === null ? null : localDate(group.last),
    subtotal_cop: cop(group.subtotal), vat_cop: cop(group.vat), total_cop: cop(total),
    allocated_vat_cop: cop(group.vat - group.unallocatedVat),
    unallocated_vat_cop: cop(group.unallocatedVat),
    stored_header_total_cop: group.missingTotals ? null : cop(group.storedTotal),
    reconciliation_difference_cop: group.missingTotals ? null : cop(group.difference),
    missing_header_total_count: group.missingTotals,
    fallback_line_total_count: group.fallbackLines,
    anomaly_count: group.anomalyCount,
    by_category: byCategory.map(({ category, amounts, total: categoryTotal }) => ({
      category_id: category.id, category_name: category.name,
      header_count: amounts.headers.size, detail_count: amounts.details,
      subtotal_cop: cop(amounts.subtotal), vat_cop: cop(amounts.vat), total_cop: cop(categoryTotal),
      percent: percent(categoryTotal, total), subtotal_percent: percent(amounts.subtotal, group.subtotal),
    })),
  };
}

function reconcile(header) {
  const addAnomaly = (code, fields = {}) => header.anomalies.push({
    code, header_id: header.id, branch_id: header.branchId, ...fields,
  });
  header.subtotal = header.lines.reduce((sum, line) => sum + line.subtotal, 0n);
  header.unallocatedVat = 0n;
  header.anomalies = [];
  if (!header.lines.length) addAnomaly("HEADER_WITHOUT_DETAILS");
  for (const line of header.lines) {
    line.vat = 0n;
    if (line.subtotal < 0n) addAnomaly("NEGATIVE_LINE_TOTAL", { detail_id: line.id });
    if (line.quantity < 0n || line.amount < 0n) addAnomaly("NEGATIVE_LINE_INPUT", { detail_id: line.id });
  }
  if (header.total === null) addAnomaly("MISSING_HEADER_TOTAL");
  else if (header.total !== header.subtotal + header.vat) addAnomaly("HEADER_TOTAL_MISMATCH", {
    stored_total_cop: cop(header.total), reconstructed_total_cop: cop(header.subtotal + header.vat),
    difference_cop: cop(header.total - header.subtotal - header.vat),
  });
  if (header.vat === 0n) return;
  const taxable = header.lines.filter(line => line.includeVat);
  const base = taxable.reduce((sum, line) => sum + line.subtotal, 0n);
  if (header.vat < 0n || base <= 0n || taxable.some(line => line.subtotal < 0n)) {
    header.unallocatedVat = header.vat;
    addAnomaly(header.vat < 0n ? "NEGATIVE_VAT" : "VAT_WITHOUT_VALID_TAXABLE_BASE", { vat_cop: cop(header.vat) });
    return;
  }
  // Largest remainder allocates the stored IVA exactly, including rounding.
  // Numeric line id breaks ties independently of input or pagination order.
  const shares = taxable.map(line => {
    const product = header.vat * line.subtotal;
    line.vat = product / base;
    return { line, remainder: product % base };
  }).sort((a, b) => a.remainder === b.remainder ? compareIds(a.line.id, b.line.id) : a.remainder > b.remainder ? -1 : 1);
  let remaining = header.vat - shares.reduce((sum, share) => sum + share.line.vat, 0n);
  for (const share of shares) {
    if (remaining === 0n) break;
    share.line.vat++;
    remaining--;
  }
  if (remaining !== 0n) throw new Error("IVA allocation failed");
}

/**
 * Summarize supplied expense rows, using header dates and branch denominators.
 * All arrays must be completely fetched by the caller. Every detail must have
 * its header/catalog references supplied, including out-of-window details.
 * Structural or tenant inconsistencies throw. Accounting anomalies return
 * complete:false and retain explicitly labelled reconstructed/recorded totals.
 * `total_cop` is subtotal + stored IVA; per-category IVA is an allocation.
 * No names of expense concepts, employees, notes or payment rows are emitted.
 */
export function expenseSummary(data, options) {
  if (!data || !options) throw new Error("Expense data and options are required");
  const from = instant(options.from, "from"), to = instant(options.to, "to"), asOf = instant(options.asOf, "asOf");
  if (from >= to || to > asOf) throw new Error("Invalid report window; require from < to <= asOf");
  const branches = index(data.branches, "branch", row => ({ name: name(row.name, "branch.name") }));
  const categories = index(data.categories, "category", row => ({ name: name(row.name, "category.name") }));
  const expenses = index(data.expenses, "expense", row => {
    const categoryId = id(row.category_id, "expense.category_id");
    if (!categories.has(categoryId)) throw new Error(`Unknown category ${categoryId}`);
    return { categoryId };
  });
  const headers = index(data.headers, "header", row => {
    const branchId = id(row.branch_id, "header.branch_id");
    if (!branches.has(branchId)) throw new Error(`Unknown branch ${branchId}`);
    return {
      branchId, createdAt: instant(row.created_at, "header.created_at"),
      total: row.total === null ? null : decimal(row.total, 2, "header.total"),
      vat: decimal(row.vat_amount, 2, "header.vat_amount"), lines: [],
    };
  });
  const details = index(data.details, "detail", (row, detailId) => {
    const headerId = id(row.header_id, "detail.header_id"), expenseId = id(row.expense_id, "detail.expense_id");
    const header = headers.get(headerId), expense = expenses.get(expenseId);
    if (!header) throw new Error(`Unknown header ${headerId} for detail ${detailId}`);
    if (!expense) throw new Error(`Unknown expense ${expenseId} for detail ${detailId}`);
    if (id(row.branch_id, "detail.branch_id") !== header.branchId) throw new Error(`Branch mismatch for detail ${detailId}`);
    if (instant(row.expense_created_at, "detail.expense_created_at") !== header.createdAt)
      throw new Error(`Header date mismatch for detail ${detailId}`);
    const quantity = decimal(row.quantity, 2, "detail.quantity"), amount = decimal(row.amount, 0, "detail.amount");
    return {
      headerId, categoryId: expense.categoryId, quantity, amount,
      subtotal: row.total === null ? quantity * amount : decimal(row.total, 2, "detail.total"),
      usedFallback: row.total === null, includeVat: boolean(row.include_vat, "detail.include_vat"), vat: 0n,
    };
  });
  for (const detail of details.values()) headers.get(detail.headerId).lines.push(detail);
  const overall = bucket(), byBranch = new Map(), anomalies = [];
  for (const branch of branches.values()) byBranch.set(branch.id, { branch, totals: bucket(), months: new Map() });
  const selected = [...headers.values()].filter(header => header.createdAt >= from && header.createdAt < to)
    .sort((a, b) => a.createdAt - b.createdAt || compareIds(a.id, b.id));
  for (const header of selected) {
    reconcile(header);
    anomalies.push(...header.anomalies);
    const group = byBranch.get(header.branchId), month = localDate(header.createdAt).slice(0, 7);
    if (!group.months.has(month)) group.months.set(month, bucket());
    addHeader(overall, header);
    addHeader(group.totals, header);
    addHeader(group.months.get(month), header);
  }
  return {
    complete: anomalies.length === 0,
    tenant_id: "1", timezone: "America/Bogota", currency: "COP",
    from: new Date(from).toISOString(), to: new Date(to).toISOString(), as_of: new Date(asOf).toISOString(),
    basis: "current recorded expense lines plus stored header IVA; current catalog categories",
    totals: serializeBucket(overall, categories),
    by_branch: [...byBranch.values()].sort((a, b) => compareIds(a.branch.id, b.branch.id)).map(group => ({
      branch_id: group.branch.id, branch_name: group.branch.name,
      ...serializeBucket(group.totals, categories),
      by_month: [...group.months.entries()].sort(([a], [b]) => a.localeCompare(b)).map(([month, amounts]) => ({
        month, ...serializeBucket(amounts, categories),
      })),
    })),
    coverage: {
      provided_header_count: headers.size, provided_detail_count: details.size,
      included_header_count: overall.headers, included_detail_count: overall.details,
      excluded_header_count: headers.size - overall.headers, excluded_detail_count: details.size - overall.details,
    },
    reconciliation: {
      complete: anomalies.length === 0,
      anomaly_count: anomalies.length,
      header_total_difference_cop: overall.missingTotals ? null : cop(overall.difference),
      unallocated_vat_cop: cop(overall.unallocatedVat),
      missing_header_total_count: overall.missingTotals,
    },
    anomalies,
  };
}

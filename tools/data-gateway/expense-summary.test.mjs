import assert from "node:assert/strict";
import test from "node:test";
import { expenseSummary } from "./helpers/expense-summary.js";

const options = {
  from: "2026-01-01T00:00:00-05:00", to: "2026-12-16T00:00:00-05:00", asOf: "2026-12-16T05:00:00Z",
};
function fixture() {
  return {
    branches: [{ id: "1", tenant_id: "1", name: "Santander" }, { id: "2", tenant_id: "1", name: "Manrique" }],
    categories: [{ id: "1", tenant_id: "1", name: "Insumos" }, { id: "2", tenant_id: "1", name: "Nómina" },
      { id: "7", tenant_id: "1", name: "Inversión local" }, { id: "11", tenant_id: "1", name: "Retribucion" }],
    expenses: [{ id: "1", tenant_id: "1", category_id: "1", name: "Ingredient" },
      { id: "2", tenant_id: "1", category_id: "2", name: "Private employee name" }],
    headers: [], details: [],
  };
}
function addHeader(data, { id = "1", branch = "1", date = "2026-03-23T00:00:00Z", total = "100.00", vat = "0.00", lines } = {}) {
  data.headers.push({ id, tenant_id: "1", branch_id: branch, created_at: JSON.stringify(date), total, vat_amount: vat });
  for (const [i, line] of (lines ?? [{ total: "100.00" }]).entries()) {
    data.details.push({ id: String(BigInt(id) * 100n + BigInt(i)), tenant_id: "1", header_id: id, branch_id: branch,
      expense_created_at: JSON.stringify(date), created_at: '"2026-12-15T20:00:00Z"', expense_id: "1",
      quantity: "1.00", amount: "100", include_vat: "false", ...line });
  }
}
const category = (group, id) => group.by_category.find(row => row.category_id === id);

test("stored line total overrides quantity times amount, including explicit zero", () => {
  const data = fixture();
  addHeader(data, { total: "95.00", lines: [{ quantity: "2.00", amount: "100", total: "95.00" },
    { quantity: "1.00", amount: "999", total: "0.00" }] });
  const result = expenseSummary(data, options);
  assert.equal(result.complete, true);
  assert.equal(result.totals.total_cop, "95.00");
  assert.equal(result.totals.fallback_line_total_count, 0);
  assert.equal(result.totals.detail_count, 2);
});

test("fallback quantity times unit amount preserves decimal cents exactly", () => {
  const data = fixture();
  addHeader(data, { total: "2.97", lines: [{ quantity: "0.99", amount: "3", total: null }] });
  const result = expenseSummary(data, options);
  assert.equal(result.complete, true);
  assert.equal(result.totals.total_cop, "2.97");
  assert.equal(result.totals.fallback_line_total_count, 1);
});

test("IVA applies only to flagged lines and percentages use each branch denominator", () => {
  const data = fixture();
  addHeader(data, { total: "169.00", vat: "19.00", lines: [
    { total: "100.00", include_vat: "true" }, { total: "50.00", expense_id: "2" },
  ] });
  addHeader(data, { id: "2", branch: "2", total: "200.00", lines: [{ total: "200.00", expense_id: "2" }] });
  const result = expenseSummary(data, options);
  assert.equal(result.complete, true);
  assert.equal(result.totals.total_cop, "369.00");
  const [santander, manrique] = result.by_branch;
  assert.equal(category(santander, "1").vat_cop, "19.00");
  assert.equal(category(santander, "1").percent, 70.41);
  assert.equal(category(santander, "2").vat_cop, "0.00");
  assert.equal(category(santander, "2").percent, 29.59);
  assert.equal(category(manrique, "2").percent, 100);
  assert.equal(category(manrique, "1").percent, 0);
  assert.equal(category(santander, "7").total_cop, "0.00");
  assert.equal(category(santander, "11").total_cop, "0.00");
  assert.equal(JSON.stringify(result).includes("Private employee name"), false);
  assert.doesNotThrow(() => JSON.stringify(result));
});

test("largest remainder is exact, numerical-id deterministic, and independent of input order", () => {
  const data = fixture();
  addHeader(data, { total: "3.01", vat: "0.01", lines: [
    { id: "20", total: "2.00", include_vat: "true", expense_id: "2" },
    { id: "10", total: "1.00", include_vat: "true" },
  ] });
  const result = expenseSummary(data, options);
  assert.equal(result.complete, true);
  assert.equal(category(result.by_branch[0], "2").vat_cop, "0.01");
  assert.equal(category(result.by_branch[0], "1").vat_cop, "0.00");
  assert.equal(result.totals.allocated_vat_cop, "0.01");
  assert.deepEqual(expenseSummary({ ...data, details: [...data.details].reverse() }, options), result);
  data.details[0].total = "1.00";
  data.headers[0].total = "2.01";
  const tied = expenseSummary(data, options);
  assert.equal(category(tied.by_branch[0], "1").vat_cop, "0.01");
  assert.equal(category(tied.by_branch[0], "2").vat_cop, "0.00");
});

test("header dates control filtering and Colombia month, not newer detail dates", () => {
  const data = fixture();
  addHeader(data, { id: "1", date: "2026-04-01T04:59:59Z" });
  addHeader(data, { id: "2", date: "2026-04-01T05:00:00Z" });
  const result = expenseSummary(data, { ...options, from: "2026-03-01T05:00:00Z", to: "2026-04-01T05:00:00Z" });
  assert.equal(result.totals.header_count, 1);
  assert.equal(result.by_branch[0].by_month[0].month, "2026-03");
  assert.equal(result.by_branch[0].first_expense_date, "2026-03-31");
  assert.equal(result.coverage.excluded_header_count, 1);
  assert.equal(result.coverage.excluded_detail_count, 1);
  const year = expenseSummary(data, options);
  assert.deepEqual(year.by_branch[0].by_month.map(row => row.month), ["2026-03", "2026-04"]);
});

test("a header can contribute to two categories but header counts are distinct", () => {
  const data = fixture();
  addHeader(data, { lines: [{ total: "20.00" }, { total: "30.00" }, { total: "50.00", expense_id: "2" }] });
  const result = expenseSummary(data, options);
  assert.equal(result.totals.header_count, 1);
  assert.equal(category(result.by_branch[0], "1").header_count, 1);
  assert.equal(category(result.by_branch[0], "1").detail_count, 2);
  assert.equal(category(result.by_branch[0], "2").header_count, 1);
});

test("header mismatch is incomplete even when opposite mismatches cancel in the sum", () => {
  const data = fixture();
  addHeader(data, { total: "101.00" });
  addHeader(data, { id: "2", total: "99.00" });
  const result = expenseSummary(data, options);
  assert.equal(result.complete, false);
  assert.equal(result.reconciliation.header_total_difference_cop, "0.00");
  assert.equal(result.anomalies.length, 2);
  assert.equal(result.anomalies[0].code, "HEADER_TOTAL_MISMATCH");
});

test("IVA with no taxable base is retained unallocated and cannot certify a category split", () => {
  const data = fixture();
  addHeader(data, { total: "119.00", vat: "19.00" });
  const result = expenseSummary(data, options);
  assert.equal(result.complete, false);
  assert.equal(result.totals.total_cop, "119.00");
  assert.equal(result.totals.unallocated_vat_cop, "19.00");
  assert.equal(category(result.by_branch[0], "1").total_cop, "100.00");
  assert.equal(result.anomalies[0].code, "VAT_WITHOUT_VALID_TAXABLE_BASE");
});

test("missing stored totals and missing detail rows are explicit incomplete evidence", () => {
  const data = fixture();
  addHeader(data, { total: null });
  addHeader(data, { id: "2", total: "0.00", lines: [] });
  const result = expenseSummary(data, options);
  assert.equal(result.complete, false);
  assert.equal(result.totals.stored_header_total_cop, null);
  assert.equal(result.totals.total_cop, "100.00");
  assert.deepEqual(result.anomalies.map(row => row.code), ["MISSING_HEADER_TOTAL", "HEADER_WITHOUT_DETAILS"]);
});

test("duplicate records and cross-tenant rows fail closed for every dataset", () => {
  for (const field of ["headers", "details", "expenses", "categories", "branches"]) {
    const data = fixture(); addHeader(data);
    data[field].push({ ...data[field][0] });
    assert.throws(() => expenseSummary(data, options), /Duplicate/);
    data[field].pop();
    data[field][0].tenant_id = "2";
    assert.throws(() => expenseSummary(data, options), /Tenant mismatch/);
  }
});

test("missing catalog/header/branch references and conflicting detail identities fail closed", () => {
  for (const [mutate, message] of [
    [data => { data.expenses[0].category_id = "99"; }, /Unknown category/],
    [data => { data.details[0].expense_id = "99"; }, /Unknown expense/],
    [data => { data.details[0].header_id = "99"; }, /Unknown header/],
    [data => { data.headers[0].branch_id = "99"; }, /Unknown branch/],
    [data => { data.details[0].branch_id = "2"; }, /Branch mismatch/],
    [data => { data.details[0].expense_created_at = "2026-03-24T00:00:00Z"; }, /Header date mismatch/],
  ]) {
    const data = fixture(); addHeader(data); mutate(data);
    assert.throws(() => expenseSummary(data, options), message);
  }
});

test("money and identifiers above floating-point cent precision stay exact", () => {
  const data = fixture();
  addHeader(data, { id: "9007199254740993", total: "90071992547409.93", lines: [{ total: "90071992547409.93" }] });
  const result = expenseSummary(data, options);
  assert.equal(result.complete, true);
  assert.equal(result.totals.total_cop, "90071992547409.93");
  assert.equal(category(result.by_branch[0], "1").percent, 100);
});

test("empty periods have safe zero denominators and preserve all branches and categories", () => {
  const result = expenseSummary(fixture(), options);
  assert.equal(result.complete, true);
  assert.equal(result.totals.total_cop, "0.00");
  assert.equal(result.totals.first_expense_at, null);
  assert.equal(result.by_branch.length, 2);
  assert.equal(result.by_branch[1].by_category.length, 4);
  assert.ok(result.by_branch[0].by_category.every(row => row.percent === 0));
});

test("invalid windows and non-cent monetary input are rejected instead of rounded silently", () => {
  assert.throws(() => expenseSummary(fixture(), { ...options, from: options.to }), /Invalid report window/);
  assert.throws(() => expenseSummary(fixture(), { ...options, asOf: "2026-01-01T05:00:00Z" }), /Invalid report window/);
  assert.throws(() => expenseSummary(fixture(), { ...options, from: "2026-01-01" }), /ISO instant/);
  const data = fixture(); addHeader(data, { total: "100.001" });
  assert.throws(() => expenseSummary(data, options), /Invalid header.total/);
});

test("negative source amounts remain visible as accounting anomalies", () => {
  const data = fixture();
  addHeader(data, { total: "-1.00", lines: [{ total: "-1.00" }] });
  const result = expenseSummary(data, options);
  assert.equal(result.complete, false);
  assert.equal(result.totals.total_cop, "-1.00");
  assert.equal(result.anomalies[0].code, "NEGATIVE_LINE_TOTAL");
});

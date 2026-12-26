import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { createServer } from "node:http";
import test from "node:test";
import { chromium } from "playwright";

test("the project label filter is saved before a refresh or server round trip", async () => {
  const script = await readFile(new URL("../../Snet.Yolo.Tasks.Shared/wwwroot/js/snet-image.js", import.meta.url));
  const server = createServer((request, response) => {
    if (request.url === "/snet-image.js") {
      response.setHeader("Content-Type", "text/javascript");
      response.end(script);
      return;
    }
    response.setHeader("Content-Type", "text/html; charset=utf-8");
    response.end(`<!doctype html><script src="/snet-image.js"></script>
      <input id="project-task-search" data-project-id="alpha">
      <select id="project-label-filter" data-project-id="alpha"><option value="">All</option><option>纸 + 棉</option></select>`);
  });
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  let browser;
  try {
    browser = await chromium.launch({ headless: true });
    const page = await browser.newPage();
    const base = "http://127.0.0.1:" + server.address().port;
    await page.goto(base + "/project/alpha?page=2&q=sample");
    await page.evaluate(() => window.snetRememberProjectList("alpha"));
    assert.equal(await page.evaluate(() => window.snetReadProjectListQuery("alpha")), "page=2&q=sample");
    assert.equal(await page.evaluate(() => window.snetReadProjectListQuery("beta")), "");
    await page.fill("#project-task-search", "木 + 棉");
    await page.reload();
    assert.equal(new URL(page.url()).searchParams.get("q"), "木 + 棉");
    assert.equal(new URL(page.url()).searchParams.get("page"), null);
    await page.goto(base + "/project/alpha?page=2&q=sample");
    const saved = await page.evaluate(() => {
      history.replaceState({ index: 2 }, "");
      const filter = document.getElementById("project-label-filter");
      filter.value = "纸 + 棉";
      filter.dispatchEvent(new Event("change", { bubbles: true }));
      const query = new URL(location.href).searchParams;
      return { label: query.get("label"), page: query.get("page"), search: query.get("q"), history: history.state };
    });
    assert.deepEqual(saved, { label: "纸 + 棉", page: null, search: "sample", history: { index: 2 } });
    await page.reload();
    assert.equal(await page.evaluate(() => window.snetReadProjectLabelFilter("alpha")), "纸 + 棉");
    await page.goto(base + "/project/beta");
    assert.equal(await page.evaluate(() => window.snetReadProjectListQuery("alpha")), "q=sample");
    assert.equal(await page.evaluate(() => window.snetReadProjectLabelFilter("beta")), null);
    await page.goto(base + "/project/alpha?label=other");
    assert.equal(await page.evaluate(() => window.snetReadProjectLabelFilter("alpha")), "other");
    await page.goto(base + "/project/alpha");
    assert.equal(await page.evaluate(() => window.snetReadProjectLabelFilter("alpha")), "纸 + 棉");
    await page.evaluate(() => document.getElementById("project-label-filter").dispatchEvent(new Event("change", { bubbles: true })));
    await page.reload();
    assert.equal(await page.evaluate(() => window.snetReadProjectLabelFilter("alpha")), null);
  } finally {
    await browser?.close();
    await new Promise(resolve => server.close(resolve));
  }
});

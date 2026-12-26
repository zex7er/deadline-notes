import assert from "node:assert/strict";
import test from "node:test";
import { deadlineFor, editorDocument, localInput, reminderFor, summary } from "./model.js";

test("manual deadline validation and round trip", () => {
  const date = deadlineFor("2027-03-18", "1630");
  assert.deepEqual(localInput(date), ["2027-03-18", "16:30"]);
  assert.equal(deadlineFor("2027-03-18", "25:00"), null);
  assert.equal(deadlineFor("2027-02-31", "12:00"), null);
});

test("days preserve local time and hours use elapsed time", () => {
  const date = deadlineFor("2027-03-18", "16:30");
  assert.deepEqual(localInput(reminderFor(date, 2, "days")), ["2027-03-16", "16:30"]);
  assert.equal(date - reminderFor(date, 4, "hours"), 4 * 3_600_000);
  assert.equal(reminderFor(date, 0, "days"), null);
});

test("summary is short and the editor keeps its full content", () => {
  const text = "длинная заметка ".repeat(200).trim();
  const body = JSON.stringify(editorDocument(text));
  assert.equal(editorDocument(body).content[0].content[0].text, text);
  assert.equal(summary(body).length, 300);
  assert.equal(summary("текст\nзаметки"), "текст заметки");
});

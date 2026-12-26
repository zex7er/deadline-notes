import assert from "node:assert/strict";
import test from "node:test";
import { deadlineFor, editorDocument, localInput, orderedNotes, reminderFor, summary } from "./model.js";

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

test("notes sort by priority, then deadline, and filter without altering the source", () => {
  const notes = [
    { id: "low-first", priority: "low", deadline: "2027-01-01" },
    { id: "high-unscheduled", priority: "high", deadline: null },
    { id: "high-later", priority: "high", deadline: "2027-02-01" },
    { id: "medium", priority: "medium", deadline: "2027-01-02" },
    { id: "high-urgent", priority: "high", deadline: "2027-01-03" }
  ];
  assert.deepEqual(orderedNotes(notes).map(note => note.id),
    ["high-urgent", "high-later", "high-unscheduled", "medium", "low-first"]);
  assert.deepEqual(orderedNotes(notes, "low").map(note => note.id), ["low-first"]);
  assert.equal(notes[0].id, "low-first");
});

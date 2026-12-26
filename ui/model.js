// The editor uses local dates. The backend stores deadline and reminder instants in UTC.
export function localInput(instant) {
  if (!instant) return ["", ""];
  const date = new Date(instant);
  const pad = value => String(value).padStart(2, "0");
  return [
    [date.getFullYear(), pad(date.getMonth() + 1), pad(date.getDate())].join("-"),
    [pad(date.getHours()), pad(date.getMinutes())].join(":")
  ];
}

export function deadlineFor(day, text) {
  const time = text.trim().replace(":", "");
  if (!day || !/^(?:[01][0-9]|2[0-3])[0-5][0-9]$/.test(time)) return null;
  const formatted = time.slice(0, 2) + ":" + time.slice(2);
  const instant = new Date(day + "T" + formatted);
  if (!Number.isFinite(instant.getTime())) return null;
  const [parsedDay, parsedTime] = localInput(instant);
  return parsedDay === day && parsedTime === formatted ? instant : null;
}

export function reminderFor(deadline, amount, unit) {
  if (!deadline || !Number.isInteger(amount) || amount < 1 || amount > 365) return null;
  const result = new Date(deadline);
  if (unit === "days") result.setDate(result.getDate() - amount);
  else if (unit === "hours") result.setTime(result.getTime() - amount * 3_600_000);
  else return null;
  return result;
}

export function editorDocument(value) {
  if (typeof value !== "string") return { type: "doc", content: [{ type: "paragraph" }] };
  try {
    const doc = JSON.parse(value);
    if (doc?.type === "doc" && Array.isArray(doc.content)) return doc;
  } catch {
    // Older plain-text notes remain readable.
  }
  return { type: "doc", content: value.split("\n").map(line => ({
    type: "paragraph",
    content: line ? [{ type: "text", text: line }] : []
  })) };
}

export function summary(value) {
  const parts = [];
  function visit(node) {
    if (typeof node?.text === "string") parts.push(node.text);
    if (Array.isArray(node?.content)) node.content.forEach(visit);
  }
  visit(editorDocument(value));
  return parts.join(" ").slice(0, 300);
}

const priorityRank = { high: 0, medium: 1, low: 2 };
const timestamp = (value, fallback) => {
  const parsed = value ? Date.parse(value) : NaN;
  return Number.isFinite(parsed) ? parsed : fallback;
};

/** Shows the most urgent notes first without changing the saved order. */
export function orderedNotes(notes, priority = "") {
  return notes.filter(note => !priority || note.priority === priority).sort((a, b) => {
    const rank = (priorityRank[a.priority] ?? 3) - (priorityRank[b.priority] ?? 3);
    if (rank) return rank;
    const deadlineA = timestamp(a.deadline, Infinity);
    const deadlineB = timestamp(b.deadline, Infinity);
    if (deadlineA !== deadlineB) return deadlineA < deadlineB ? -1 : 1;
    return timestamp(b.created, 0) - timestamp(a.created, 0);
  });
}

export function isOverdue(note, now = Date.now()) {
  return timestamp(note.deadline, Infinity) <= now;
}

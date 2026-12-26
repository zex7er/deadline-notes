import { Editor } from "@tiptap/core";
import StarterKit from "@tiptap/starter-kit";
import { deadlineFor, editorDocument, localInput, reminderFor, summary } from "./model.js";

const root = document.querySelector("#notes-preview");
const form = root.querySelector(".np-editor");
const fields = form.elements;
const feedback = root.querySelector(".np-feedback");
const layout = root.querySelector(".np-layout");
const divider = root.querySelector(".np-divider");
const viewer = root.querySelector(".np-viewer");
const bridge = window.chrome?.webview;
const limits = { file: 12 * 1024 * 1024, count: 32 };
const requests = new Map();
const files = new Map();
const labels = { low: "Низкий", medium: "Средний", high: "Высокий" };
const dateFormat = new Intl.DateTimeFormat("ru-RU", { day: "numeric", month: "long", hour: "2-digit", minute: "2-digit" });
const displayDate = value => dateFormat.format(new Date(value)).replace(" в ", ", ");
const picturePath = id => "/picture/" + id.replaceAll("-", "");
const button = (text, className = "") => {
  const control = document.createElement("button");
  control.type = "button";
  control.className = className;
  control.textContent = text;
  return control;
};

let ticket = 0;
let notes = [];
let current = null;
let draftFiles = [];
let revision = 0;
let dirty = false;
let busy = false;
let preferredSplit = 36;
let split = 36;
let drag = null;

function request(action, data = null) {
  if (!bridge) return Promise.reject(new Error("Откройте приложение DeadlineNotes.exe."));
  return new Promise((resolve, reject) => {
    const id = ++ticket;
    const timeout = setTimeout(() => {
      requests.delete(id);
      reject(new Error("Приложение не ответило на команду."));
    }, 120_000);
    requests.set(id, { resolve, reject, timeout });
    try { bridge.postMessage({ ticket: id, action, data }); }
    catch (error) {
      clearTimeout(timeout);
      requests.delete(id);
      reject(error);
    }
  });
}

function accept(event) {
  const message = event.data;
  const pending = requests.get(message?.ticket);
  if (!pending) return;
  requests.delete(message.ticket);
  clearTimeout(pending.timeout);
  if (message.error) pending.reject(new Error(message.error));
  else pending.resolve(message.result);
}

bridge?.addEventListener("message", accept);

function show(message = "") { feedback.textContent = message; }
function report(error) { show(error instanceof Error ? error.message : "Операция не выполнена."); }

const toolbar = Array.from(root.querySelectorAll(".np-tools button"));
const commands = { bold: "toggleBold", italic: "toggleItalic", bulletList: "toggleBulletList" };
const editor = new Editor({
  element: root.querySelector(".np-rich"),
  injectCSS: false,
  extensions: [StarterKit.configure({ link: false })],
  editorProps: { attributes: { role: "textbox", "aria-label": "Заметка", "aria-multiline": "true" } },
  onUpdate: () => { dirty = true; },
  onTransaction: ({ editor: value }) => {
    toolbar.forEach(control => control.setAttribute("aria-pressed", String(value.isActive(control.dataset.format))));
  }
});
toolbar.forEach(control => control.addEventListener("click", () => {
  editor.chain().focus()[commands[control.dataset.format]]().run();
}));

function updateReminder() {
  fields.priority.dataset.priority = fields.priority.value;
  fields.dueTime.required = Boolean(fields.deadline.value);
  const deadline = deadlineFor(fields.deadline.value, fields.dueTime.value);
  fields.reminder.disabled = !deadline;
  const enabled = Boolean(deadline && fields.reminder.checked);
  fields.amount.disabled = fields.unit.disabled = !enabled;
  const time = enabled ? reminderFor(deadline, fields.amount.valueAsNumber, fields.unit.value) : null;
  const output = root.querySelector(".np-when");
  output.textContent = time ? displayDate(time) : !deadline && fields.deadline.value ? "Введите время ЧЧ:ММ" : enabled ? "Укажите интервал от 1 до 365" : "";
  return { deadline, time };
}

function renderList() {
  const list = root.querySelector(".np-items");
  list.replaceChildren();
  for (const note of notes) {
    const card = button("", "np-note");
    card.setAttribute("aria-pressed", String(current?.id === note.id));
    const header = document.createElement("span");
    header.className = "np-note-head";
    const title = document.createElement("strong");
    title.textContent = note.title;
    const priority = document.createElement("span");
    priority.className = "np-tag " + (labels[note.priority] ? note.priority : "medium");
    priority.textContent = labels[note.priority] ?? "Средний";
    header.append(title, priority);
    const snippet = document.createElement("span");
    snippet.className = "np-snippet";
    snippet.textContent = summary(note.body);
    const due = document.createElement("span");
    due.className = "np-date";
    due.textContent = note.deadline ? "Дедлайн · " + displayDate(note.deadline) : "Без дедлайна";
    card.append(header, snippet, due);
    card.addEventListener("click", () => openNote(note));
    list.append(card);
  }
}

function select(note) {
  ++revision;
  current = note;
  draftFiles = [...(note?.files || [])];
  fields.title.value = note?.title || "";
  fields.priority.value = note?.priority || "medium";
  [fields.deadline.value, fields.dueTime.value] = localInput(note?.deadline);
  fields.reminder.checked = Boolean(note?.reminder);
  fields.unit.value = note?.reminderUnit || "days";
  fields.amount.value = note?.reminderAmount || 1;
  editor.commands.setContent(editorDocument(note?.body), { emitUpdate: false });
  root.querySelector(".np-created").textContent = note?.created ? "Опубликовано " + displayDate(note.created) : "Новая задача";
  dirty = false;
  show();
  updateReminder();
  renderFiles();
  renderList();
}

function openNote(note) {
  if (busy) return;
  if (dirty && !window.confirm("Перейти к другой карточке без сохранения изменений?")) return;
  select(note);
  if (!note) fields.title.focus();
}

function renderFiles() {
  const pictures = root.querySelector(".np-images");
  const other = root.querySelector(".np-files");
  pictures.replaceChildren();
  other.replaceChildren();
  for (const id of draftFiles) {
    const file = files.get(id);
    if (!file) continue;
    const row = document.createElement("div");
    row.className = "np-attachment";
    const previewable = Boolean(file.imageType) && file.size <= limits.file;
    const action = button(file.name, "np-file");
    action.setAttribute("aria-label", (previewable ? "Открыть " : "Сохранить копию ") + file.name);
    action.addEventListener("click", () => {
      if (!previewable) { request("export", id).catch(report); return; }
      viewer.querySelector(".np-view-title").textContent = file.name;
      const image = viewer.querySelector("img");
      image.alt = file.name;
      image.src = picturePath(id);
      viewer.showModal();
    });
    const remove = button("×", "np-remove");
    remove.setAttribute("aria-label", "Убрать " + file.name);
    remove.addEventListener("click", () => {
      draftFiles = draftFiles.filter(value => value !== id);
      dirty = true;
      renderFiles();
    });
    row.append(action, remove);
    (previewable ? pictures : other).append(row);
  }
}

function appendFiles(attachments, expectedRevision) {
  for (const file of attachments) {
    files.set(file.id, file);
    if (expectedRevision === revision && draftFiles.length < limits.count) {
      draftFiles.push(file.id);
      dirty = true;
    }
  }
  renderFiles();
}

async function attachFiles(list) {
  if (busy) return;
  busy = true;
  const snapshot = revision;
  try {
    if (list.length > limits.count - draftFiles.length) throw new Error("На одну задачу можно добавить до 32 вложений.");
    if (list.some(file => file.size > limits.file)) throw new Error("При перетаскивании или вставке доступно до 12 МБ на файл. Для большого файла используйте кнопку прикрепления.");
    for (const file of list) {
      const bytes = new Uint8Array(await file.arrayBuffer());
      const blocks = [];
      for (let offset = 0; offset < bytes.length; offset += 16384) {
        blocks.push(String.fromCharCode(...bytes.subarray(offset, offset + 16384)));
      }
      appendFiles([await request("attach", { name: file.name || "Скриншот", base64: btoa(blocks.join("")) })], snapshot);
    }
    show();
  } catch (error) { report(error); }
  finally { busy = false; }
}

root.querySelector(".np-file").addEventListener("click", async () => {
  if (busy) return;
  busy = true;
  try {
    const picked = await request("pick");
    appendFiles(picked, revision);
    show(draftFiles.length === limits.count ? "Достигнут предел числа вложений в задаче." : "");
  } catch (error) { report(error); }
  finally { busy = false; }
});
root.querySelector(".np-add").addEventListener("click", () => openNote(null));
viewer.querySelector(".np-view-close").addEventListener("click", () => viewer.close());
viewer.addEventListener("close", () => viewer.querySelector("img").removeAttribute("src"));
viewer.querySelector("img").addEventListener("error", () => { if (viewer.open) viewer.close(); show("Не удалось открыть изображение."); });

const dropZone = root.querySelector(".np-rich-wrap");
const hasFiles = event => Array.from(event.dataTransfer?.types || []).includes("Files");
for (const name of ["dragenter", "dragover"]) dropZone.addEventListener(name, event => {
  if (!hasFiles(event)) return;
  event.preventDefault();
  event.stopPropagation();
  event.dataTransfer.dropEffect = "copy";
  dropZone.classList.add("np-dropping");
}, true);
dropZone.addEventListener("dragleave", event => {
  if (!dropZone.contains(event.relatedTarget)) dropZone.classList.remove("np-dropping");
});
dropZone.addEventListener("drop", event => {
  dropZone.classList.remove("np-dropping");
  const list = Array.from(event.dataTransfer?.files || []);
  if (!list.length) return;
  event.preventDefault();
  event.stopPropagation();
  void attachFiles(list);
}, true);
dropZone.addEventListener("paste", event => {
  const list = Array.from(event.clipboardData?.files || []);
  if (!list.length) return;
  event.preventDefault();
  event.stopPropagation();
  void attachFiles(list);
}, true);

form.addEventListener("input", () => { dirty = true; updateReminder(); });
form.addEventListener("submit", async event => {
  event.preventDefault();
  if (busy) return;
  const { deadline, time } = updateReminder();
  if ((fields.deadline.value && !deadline) || (fields.reminder.checked && deadline && !time)) {
    show("Проверьте время дедлайна и интервал напоминания.");
    return;
  }
  busy = true;
  try {
    const saved = await request("save", {
      id: current?.id ?? null,
      title: fields.title.value,
      body: JSON.stringify(editor.getJSON()),
      priority: fields.priority.value,
      deadline: deadline?.toISOString() ?? null,
      reminder: time?.toISOString() ?? null,
      files: draftFiles,
      reminderAmount: Number.isInteger(fields.amount.valueAsNumber) && fields.amount.valueAsNumber >= 1 && fields.amount.valueAsNumber <= 365 ? fields.amount.valueAsNumber : 1,
      reminderUnit: fields.unit.value
    });
    const index = notes.findIndex(note => note.id === saved.id);
    if (index < 0) notes.unshift(saved);
    else notes[index] = saved;
    select(saved);
    show("Сохранено");
  } catch (error) { report(error); }
  finally { busy = false; }
});

function span() {
  const style = getComputedStyle(layout);
  const padding = parseFloat(style.paddingLeft);
  return { start: layout.getBoundingClientRect().left + padding, width: layout.clientWidth - padding - parseFloat(style.paddingRight) - divider.offsetWidth };
}

function resize(percent) {
  const { width } = span();
  if (!divider.offsetWidth || width < 500) return;
  split = Math.max(210, Math.min(width - 290, width * percent / 100)) / width * 100;
  layout.style.setProperty("--np-left", split + "fr");
  layout.style.setProperty("--np-right", (100 - split) + "fr");
  divider.setAttribute("aria-valuenow", Math.round(split));
}

function commitWidth() {
  if (preferredSplit === split) return;
  preferredSplit = split;
  void request("resize", split).catch(report);
}

divider.addEventListener("pointerdown", event => {
  if (event.button !== 0 || drag) return;
  drag = { id: event.pointerId, offset: event.clientX - divider.getBoundingClientRect().left, original: split };
  divider.setPointerCapture(event.pointerId);
  divider.classList.add("np-dragging");
});
divider.addEventListener("pointermove", event => {
  if (drag?.id !== event.pointerId) return;
  const { start, width } = span();
  resize(100 * (event.clientX - start - drag.offset) / width);
});
for (const type of ["pointerup", "pointercancel", "lostpointercapture"]) divider.addEventListener(type, event => {
  if (drag?.id !== event.pointerId) return;
  const changed = drag.original !== split;
  drag = null;
  divider.classList.remove("np-dragging");
  if (changed) commitWidth();
});
divider.addEventListener("keydown", event => {
  const values = { ArrowLeft: split - 3, ArrowRight: split + 3, Home: 0, End: 100 };
  if (!Object.hasOwn(values, event.key)) return;
  event.preventDefault();
  const previous = split;
  resize(values[event.key]);
  if (split !== previous) commitWidth();
});
const observer = new ResizeObserver(() => resize(drag ? split : preferredSplit));
observer.observe(layout);

window.addEventListener("pagehide", () => {
  observer.disconnect();
  bridge?.removeEventListener("message", accept);
  for (const pending of requests.values()) clearTimeout(pending.timeout);
  requests.clear();
  editor.destroy();
}, { once: true });

request("read").then(state => {
  notes = state.notes;
  state.attachments.forEach(file => files.set(file.id, file));
  preferredSplit = state.split;
  resize(preferredSplit);
  select(notes[0] ?? null);
}).catch(report);

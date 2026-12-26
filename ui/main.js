import { Editor, Extension } from "@tiptap/core";
import StarterKit from "@tiptap/starter-kit";
import { deadlineFor, editorDocument, isOverdue, localInput, orderedNotes, reminderFor, summary } from "./model.js";

const root = document.querySelector("#notes-preview");
const form = root.querySelector(".np-editor");
const fields = form.elements;
const feedback = root.querySelector(".np-feedback");
const layout = root.querySelector(".np-layout");
const divider = root.querySelector(".np-divider");
const viewer = root.querySelector(".np-viewer");
const viewStage = viewer.querySelector(".np-view-stage");
const viewImage = viewer.querySelector("img");
const viewStatus = viewer.querySelector(".np-view-status");
let viewZoom = 1;
let viewedFile = null;
const groupEditor = root.querySelector(".np-group-editor");
const confirmDialog = root.querySelector(".np-confirm");
const listKind = root.querySelector(".np-list-kind select");
const list = root.querySelector(".np-items");
const trashDialog = root.querySelector(".np-trash");
const priorityFilter = root.querySelector(".np-priority-filter");
const selectionToggle = root.querySelector(".np-select-mode");
const batchPanel = root.querySelector(".np-batch");
const batchKind = root.querySelector(".np-batch-kind");
const batchGroup = root.querySelector(".np-batch-group");
const batchPriority = root.querySelector(".np-batch-priority");
const batchApply = root.querySelector(".np-batch-apply");
const batchDelete = root.querySelector(".np-batch-delete");
const selectVisible = root.querySelector(".np-select-visible");
const selectedNotes = new Set();
const noteDragType = "application/x-deadline-notes";
const bridge = window.chrome?.webview;
const limits = { file: 12 * 1024 * 1024, count: 32 };
const requests = new Map();
const files = new Map();
const labels = { low: "Низкий", medium: "Средний", high: "Высокий" };
const dateFormat = new Intl.DateTimeFormat("ru-RU", { day: "numeric", month: "long", hour: "2-digit", minute: "2-digit" });
const displayDate = value => dateFormat.format(new Date(value)).replace(" в ", ", ");
const picturePath = (id, thumbnail = false) => (thumbnail ? "/thumbnail/" : "/picture/") + id.replaceAll("-", "");
const button = (text, className = "") => {
  const control = document.createElement("button");
  control.type = "button";
  control.className = className;
  control.textContent = text;
  return control;
};

let ticket = 0;
let notes = [];
let groups = [];
let overdueOpen = false;
let tabDeadlineTimer;
let selecting = false;
let draggedNote = null;
let current = null;
let draftFiles = [];
let revision = 0;
let draftChange = 0;
let dirty = false;
let busy = false;
let ready = false;
let closing = false;
let closeAttempt = 0;
let draftTimer;
let draftFirstChange;
let draftWrite = Promise.resolve();
let storedDraft = null;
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
function listStatus(error = "") {
  root.querySelector(".np-list-feedback").textContent = error instanceof Error ? error.message : error;
}

function markDirty() {
  ++draftChange;
  dirty = true;
  const now = performance.now();
  draftFirstChange ??= now;
  clearTimeout(draftTimer);
  draftTimer = setTimeout(() => persistDraft().catch(error => {
    show("Не удалось сохранить черновик. " + error.message);
  }), Math.max(0, Math.min(400, draftFirstChange + 2_000 - now)));
}

function draftSnapshot() {
  return JSON.stringify({
    noteId: current?.id ?? null,
    title: fields.title.value,
    groupId: fields.group.value,
    body: JSON.stringify(editor.getJSON()),
    priority: fields.priority.value,
    day: fields.deadline.value,
    hour: fields.dueHour.value,
    minute: fields.dueMinute.value,
    reminder: fields.reminder.checked,
    amount: fields.amount.value,
    unit: fields.unit.value,
    files: draftFiles
  });
}

function writeDraft(snapshot) {
  const write = draftWrite.then(async () => {
    if (snapshot === storedDraft) return;
    await request("writeDraft", snapshot);
    storedDraft = snapshot;
  });
  draftWrite = write.catch(() => {});
  return write;
}

function persistDraft() {
  clearTimeout(draftTimer);
  draftFirstChange = undefined;
  return dirty ? writeDraft(draftSnapshot()) : draftWrite;
}

function discardDraft() {
  clearTimeout(draftTimer);
  draftFirstChange = undefined;
  return writeDraft(null);
}

window.flushDraftForClose = async () => {
  if (!ready) return form.inert && !dirty;
  if (busy || closing) return false;
  const attempt = ++closeAttempt;
  closing = true;
  busy = true;
  form.inert = true;
  syncSelection();
  try {
    await persistDraft();
    return attempt === closeAttempt;
  } catch (error) {
    if (attempt === closeAttempt) {
      window.cancelDraftClose();
      report(error);
    }
    return false;
  }
};

window.cancelDraftClose = () => {
  if (!closing) return;
  ++closeAttempt;
  form.inert = false;
  closing = false;
  busy = false;
  syncSelection();
};

const ListBehavior = Extension.create({
  name: "notesListBehavior",
  priority: 1000,
  addGlobalAttributes() {
    return [{
      types: ["bulletList"],
      attributes: {
        marker: {
          default: null,
          parseHTML: element => element.dataset.marker === "dash" ? "dash" : null,
          renderHTML: attributes => attributes.marker === "dash" ? { "data-marker": "dash" } : {}
        }
      }
    }];
  },
  addKeyboardShortcuts() {
    return {
      "Shift-Enter": () => {
        if (!this.editor.isActive("listItem")) return false;
        this.editor.commands.splitListItem("listItem");
        return true;
      },
      Enter: () => {
        const editor = this.editor;
        if (!editor.isActive("listItem")) return false;
        if (editor.state.selection.$from.parent.content.size === 0)
          return editor.commands.liftListItem("listItem");
        return editor.chain().splitListItem("listItem").liftListItem("listItem").run();
      }
    };
  }
});

const toolbar = Array.from(root.querySelectorAll(".np-tools button"));
const commands = { bold: "toggleBold", italic: "toggleItalic" };
const editor = new Editor({
  element: root.querySelector(".np-rich"),
  injectCSS: false,
  extensions: [StarterKit.configure({ link: false }), ListBehavior],
  editorProps: { attributes: { role: "textbox", "aria-label": "Заметка", "aria-multiline": "true", spellcheck: "false" } },
  onUpdate: markDirty,
  onTransaction: ({ editor: value }) => {
    toolbar.forEach(control => control.setAttribute("aria-pressed", String(value.isActive(control.dataset.format))));
    listKind.value = value.isActive("orderedList") ? "ordered" :
      value.isActive("bulletList") ? (value.getAttributes("bulletList").marker === "dash" ? "dash" : "bullet") : "";
  }
});
toolbar.forEach(control => control.addEventListener("click", () => {
  editor.chain().focus()[commands[control.dataset.format]]().run();
}));
listKind.addEventListener("change", () => {
  const choice = listKind.value;
  const action = editor.chain().focus();
  if (choice === "ordered" && !editor.isActive("orderedList")) action.toggleOrderedList().run();
  else if (choice === "bullet" || choice === "dash") {
    if (!editor.isActive("bulletList")) action.toggleBulletList();
    action.updateAttributes("bulletList", { marker: choice === "dash" ? "dash" : null }).run();
  }
});

function updateReminder() {
  fields.priority.dataset.priority = fields.priority.value;
  fields.dueHour.required = fields.dueMinute.required = Boolean(fields.deadline.value);
  const deadline = deadlineFor(fields.deadline.value, fields.dueHour.value + ":" + fields.dueMinute.value);
  fields.reminder.disabled = !deadline;
  const enabled = Boolean(deadline && fields.reminder.checked);
  fields.amount.disabled = fields.unit.disabled = !enabled;
  const time = enabled ? reminderFor(deadline, fields.amount.valueAsNumber, fields.unit.value) : null;
  const output = root.querySelector(".np-when");
  output.textContent = time ? displayDate(time) : !deadline && fields.deadline.value ? "Введите время ЧЧ:ММ" : enabled ? "Укажите интервал от 1 до 365" : "";
  return { deadline, time };
}

function bindTimeInput(field, next = null) {
  field.addEventListener("input", () => {
    const digits = field.value.replace(/\D/g, "").slice(0, 2);
    if (digits !== field.value) field.value = digits;
    if (next && digits.length === 2 && field.validity.valid) {
      next.focus();
      next.select();
    }
  });
  field.addEventListener("paste", event => {
    const value = event.clipboardData?.getData("text").trim() || "";
    if (next && /^(?:[01][0-9]|2[0-3]):?[0-5][0-9]$/.test(value)) {
      event.preventDefault();
      const digits = value.replace(":", "");
      field.value = digits.slice(0, 2);
      next.value = digits.slice(2);
      field.dispatchEvent(new Event("input", { bubbles: true }));
    }
  });
}
bindTimeInput(fields.dueHour, fields.dueMinute);
bindTimeInput(fields.dueMinute);
fields.dueMinute.addEventListener("keydown", event => {
  if (event.key === "Backspace" && fields.dueMinute.value === "") fields.dueHour.focus();
});

function noteCard(note) {
    const row = document.createElement("div");
    row.className = "np-note-row";
    row.dataset.noteRow = note.id;
    const card = button("", "np-note");
    card.dataset.noteId = note.id;
    card.dataset.focusKey = "note:" + note.id;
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
    card.addEventListener("click", () => {
      if (!selecting) { openNote(note); return; }
      if (busy) return;
      if (selectedNotes.has(note.id)) selectedNotes.delete(note.id);
      else selectedNotes.add(note.id);
      syncSelection();
    });
    if (selecting) {
      row.append(card);
      return row;
    }
    card.draggable = groups.length > 0;
    card.addEventListener("dragstart", event => {
      if (busy || !event.dataTransfer || (event.target instanceof HTMLImageElement)) {
        event.preventDefault();
        return;
      }
      draggedNote = note.id;
      event.dataTransfer.setData(noteDragType, note.id);
      event.dataTransfer.effectAllowed = "move";
      card.classList.add("np-note-dragging");
    });
    card.addEventListener("dragend", clearNoteDrag);
    const menu = document.createElement("details");
    menu.className = "np-note-menu";
    const trigger = document.createElement("summary");
    trigger.textContent = "⋮";
    trigger.dataset.focusKey = "menu:" + note.id;
    trigger.setAttribute("aria-label", "Действия: " + note.title);
    const actions = document.createElement("div");
    const copy = button("Копировать задачу", "np-menu-copy");
    copy.dataset.focusKey = "copy:" + note.id;
    copy.addEventListener("click", async () => {
      menu.open = false;
      if (busy) return;
      busy = true;
      try {
        const duplicate = await request("copyNote", note.id);
        notes.unshift(duplicate);
        listStatus();
        renderList();
      } catch (error) { listStatus(error); }
      finally { busy = false; syncSelection(); }
    });
    const remove = button("Удалить заметку", "np-menu-remove");
    remove.dataset.focusKey = "remove:" + note.id;
    remove.addEventListener("click", () => {
      menu.open = false;
      removeNote(note.id);
    });
    menu.addEventListener("toggle", () => {
      if (menu.open) root.querySelectorAll(".np-note-menu[open]").forEach(other => { if (other !== menu) other.open = false; });
    });
    menu.addEventListener("keydown", event => {
      if (event.key === "Escape" && menu.open) {
        event.stopPropagation();
        menu.open = false;
        trigger.focus();
      }
    });
    actions.append(copy, remove);
    menu.append(trigger, actions);
    row.append(card, menu);
    return row;
}
root.addEventListener("click", event => {
  if (!event.target.closest(".np-note-menu")) root.querySelectorAll(".np-note-menu[open]").forEach(menu => { menu.open = false; });
});

function clearNoteDrag() {
  draggedNote = null;
  root.querySelectorAll(".np-note-dragging,.np-group-drop").forEach(element =>
    element.classList.remove("np-note-dragging", "np-group-drop"));
}

function enableDrop(section, groupId) {
  section.dataset.dropGroup = groupId ?? "";
  const canDrop = event => !selecting && !busy && draggedNote &&
    Array.from(event.dataTransfer?.types || []).includes(noteDragType) &&
    notes.some(note => note.id === draggedNote && (note.groupId ?? null) !== groupId);
  section.addEventListener("dragover", event => {
    if (!canDrop(event)) return;
    event.preventDefault();
    event.dataTransfer.dropEffect = "move";
    section.classList.add("np-group-drop");
  });
  section.addEventListener("dragleave", event => {
    if (!section.contains(event.relatedTarget)) section.classList.remove("np-group-drop");
  });
  section.addEventListener("drop", event => {
    if (!canDrop(event)) return;
    event.preventDefault();
    const id = event.dataTransfer.getData(noteDragType);
    if (id !== draggedNote) { clearNoteDrag(); return; }
    clearNoteDrag();
    void runBatch({ ids: [id], action: "move", groupId });
  });
}

function syncSelection() {
  const visible = Array.from(list.querySelectorAll(".np-note"));
  let visibleSelected = 0;
  for (const card of visible) {
    const selected = selectedNotes.has(card.dataset.noteId);
    card.dataset.multi = String(selecting);
    card.setAttribute("aria-pressed", String(selecting ? selected : current?.id === card.dataset.noteId));
    if (selected) visibleSelected++;
  }
  const hidden = selectedNotes.size - visibleSelected;
  batchPanel.querySelector(".np-batch-count").textContent =
    "Выбрано: " + selectedNotes.size + (hidden ? " · скрыто: " + hidden : "");
  const none = busy || selectedNotes.size === 0;
  batchApply.disabled = none || (batchKind.value === "move" && !batchGroup.value);
  batchDelete.disabled = none;
  selectVisible.disabled = busy || visible.length === 0;
  const allVisible = visible.length > 0 && visibleSelected === visible.length;
  selectVisible.textContent = allVisible ? "Снять выбор видимых" : "Выбрать видимые";
}

function updateBatchGroups() {
  const previous = batchGroup.value;
  batchGroup.replaceChildren(new Option("Куда перенести", ""), new Option("Без группы", "ungrouped"));
  for (const group of groups) batchGroup.add(new Option(group.name, group.id));
  batchGroup.value = Array.from(batchGroup.options).some(option => option.value === previous) ? previous : "";
}

function scheduleDeadlineRefresh(overdueIds, now) {
  clearTimeout(tabDeadlineTimer);
  let next = Infinity;
  for (const note of notes) {
    const deadline = Date.parse(note.deadline);
    if (deadline > now && deadline < next) next = deadline;
  }
  if (!notes.some(note => note.deadline)) return;
  // The periodic check detects clock corrections and resume from sleep without replacing unchanged cards.
  function checkDeadline() {
    const time = Date.now();
    if (!notes.some(note => overdueIds.has(note.id) !== isOverdue(note, time))) {
      scheduleDeadlineRefresh(overdueIds, time);
    } else if (draggedNote) {
      // Temporarily keep the drag source in the document.
      tabDeadlineTimer = setTimeout(checkDeadline, 250);
    } else {
      renderList();
    }
  }
  tabDeadlineTimer = setTimeout(checkDeadline, Math.max(100, Math.min(60_000, next - now)));
}

function renderList() {
  const active = document.activeElement;
  const focusKey = list.contains(active) ? active.dataset.focusKey : null;
  const focusedNote = list.contains(active) ? active.closest("[data-note-row]")?.dataset.noteRow : null;
  const menuNote = list.querySelector(".np-note-menu[open]")?.closest("[data-note-row]")?.dataset.noteRow;
  const scroll = document.scrollingElement?.scrollTop ?? 0;
  const listScroll = list.scrollTop;
  list.replaceChildren();
  root.querySelector(".np-note-count").textContent = "⋅ " + notes.length;
  const now = Date.now();
  const overdue = notes.filter(note => isOverdue(note, now));
  const currentNotes = notes.filter(note => !isOverdue(note, now));
  const ordered = orderedNotes(currentNotes, priorityFilter.value);
  if (menuNote && overdue.some(note => note.id === menuNote)) overdueOpen = true;
  appendOverdueDrawer(overdue);
  scheduleDeadlineRefresh(new Set(overdue.map(note => note.id)), now);
  const byGroup = new Map([[null, []]]);
  for (const note of ordered) {
    const id = note.groupId ?? null;
    if (!byGroup.has(id)) byGroup.set(id, []);
    byGroup.get(id).push(note);
  }
  const totals = new Map();
  for (const note of currentNotes) {
    const id = note.groupId ?? null;
    totals.set(id, (totals.get(id) || 0) + 1);
  }
  const ungrouped = byGroup.get(null);
  function appendUngrouped() {
    if (!groups.length) { list.append(...ungrouped.map(noteCard)); return; }
    const section = document.createElement("section");
    section.className = "np-ungrouped-section";
    const heading = document.createElement("h3");
    heading.className = "np-ungrouped";
    heading.textContent = "Без группы · " + (totals.get(null) || 0);
    section.append(heading, ...ungrouped.map(noteCard));
    enableDrop(section, null);
    list.append(section);
  }
  const shownGroups = [...groups].sort((a, b) => Number(b.pinned) - Number(a.pinned));
  if (!shownGroups.some(group => group.pinned)) appendUngrouped();
  for (const group of shownGroups) {
    if (!group.pinned && shownGroups.some(item => item.pinned) && !list.querySelector(".np-ungrouped-section")) appendUngrouped();
    const section = document.createElement("section");
    section.className = "np-group";
    const header = document.createElement("div");
    header.className = "np-group-bar";
    section.classList.toggle("np-pinned-group", Boolean(group.pinned));
    const members = byGroup.get(group.id) || [];
    const heading = button((group.collapsed ? "▸ " : "▾ ") + group.name + " · " + (totals.get(group.id) || 0), "np-group-toggle");
    heading.dataset.focusKey = "group:" + group.id;
    heading.setAttribute("aria-expanded", String(!group.collapsed));
    heading.setAttribute("aria-controls", "notes-group-" + group.id);
    heading.addEventListener("click", async () => {
      if (heading.disabled) return;
      heading.disabled = true;
      try {
        group.collapsed = await request("collapseGroup", { id: group.id, collapsed: !group.collapsed });
        renderList();
        const content = document.getElementById("notes-group-" + group.id);
        content?.parentElement?.querySelector(".np-group-toggle")?.focus({ preventScroll: true });
      } catch (error) { listStatus(error); heading.disabled = false; }
    });
    const rename = button("Изменить", "np-group-command");
    rename.dataset.focusKey = "group-rename:" + group.id;
    rename.addEventListener("click", () => editGroup(group));
    const remove = button("×", "np-group-command np-group-remove");
    remove.dataset.focusKey = "group-delete:" + group.id;
    remove.setAttribute("aria-label", "Удалить группу " + group.name);
    remove.addEventListener("click", () => confirmRemoval("Удалить группу?", "Её заметки останутся в разделе «Без группы».", async () => {
      await request("deleteGroup", group.id);
      groups = groups.filter(item => item.id !== group.id);
      notes = notes.map(note => note.groupId === group.id ? { ...note, groupId: null } : note);
      if (current?.groupId === group.id) current = { ...current, groupId: null };
      renderGroupOptions(fields.group.value);
      renderList();
    }));
    const pin = button("", "np-group-pin");
    pin.dataset.focusKey = "group-pin:" + group.id;
    const icon = document.createElement("span");
    icon.className = "np-system-icon";
    icon.setAttribute("aria-hidden", "true");
    icon.textContent = "\uE718";
    pin.append(icon);
    pin.title = (group.pinned ? "Открепить" : "Закрепить") + " группу " + group.name;
    pin.setAttribute("aria-label", pin.title);
    pin.setAttribute("aria-pressed", String(Boolean(group.pinned)));
    pin.addEventListener("click", async () => {
      pin.disabled = true;
      try {
        group.pinned = await request("pinGroup", { id: group.id, pinned: !group.pinned });
        listStatus();
        renderList();
        document.getElementById("notes-group-" + group.id)?.parentElement?.querySelector(".np-group-pin")?.focus({ preventScroll: true });
      } catch (error) { listStatus(error); pin.disabled = false; }
    });
    header.append(heading, pin, rename, remove);
    const content = document.createElement("div");
    content.id = "notes-group-" + group.id;
    content.className = "np-group-items";
    content.hidden = group.collapsed;
    if (!group.collapsed) content.append(...members.map(noteCard));
    section.append(header, content);
    enableDrop(section, group.id);
    list.append(section);
  }
  if (shownGroups.every(group => group.pinned) && shownGroups.length) appendUngrouped();
  if (priorityFilter.value && !ordered.length && !orderedNotes(overdue, priorityFilter.value).length) {
    const empty = document.createElement("p");
    empty.className = "np-filter-empty";
    empty.textContent = "Заметок с этим приоритетом нет.";
    list.append(empty);
  }
  updateBatchGroups();
  syncSelection();
  if (menuNote) {
    const menu = list.querySelector(`[data-note-row="${CSS.escape(menuNote)}"] .np-note-menu`);
    if (menu) menu.open = true;
  }
  if (focusKey) {
    const control = list.querySelector(`[data-focus-key="${CSS.escape(focusKey)}"]`) ??
      (focusedNote && overdue.some(note => note.id === focusedNote)
        ? list.querySelector(".np-overdue-drawer > summary") : null);
    (control ?? priorityFilter).focus({ preventScroll: true });
  }
  list.scrollTop = listScroll;
  if (document.scrollingElement) document.scrollingElement.scrollTop = scroll;
}

priorityFilter.addEventListener("change", renderList);
function appendOverdueDrawer(overdue) {
  const drawer = document.createElement("details");
  drawer.className = "np-overdue-drawer";
  drawer.open = overdueOpen;
  const heading = document.createElement("summary");
  heading.dataset.focusKey = "overdue";
  heading.textContent = "Просроченные ⋅ " + overdue.length;
  const contents = document.createElement("div");
  contents.className = "np-overdue-items";
  function renderDrawer() {
    contents.replaceChildren();
    if (!drawer.open) return;
    const matches = orderedNotes(overdue, priorityFilter.value);
    if (matches.length) contents.append(...matches.map(noteCard));
    else contents.append(Object.assign(document.createElement("p"), {
      className: "np-filter-empty",
      textContent: overdue.length ? "Нет просроченных задач с выбранным приоритетом." : "Просроченных заметок нет."
    }));
  }
  drawer.append(heading, contents);
  renderDrawer();
  drawer.addEventListener("toggle", () => {
    if (!drawer.isConnected || overdueOpen === drawer.open) return;
    overdueOpen = drawer.open;
    renderDrawer();
    syncSelection();
  });
  list.append(drawer);
}
selectionToggle.addEventListener("click", () => {
  if (busy) return;
  selecting = !selecting;
  if (!selecting) selectedNotes.clear();
  selectionToggle.textContent = selecting ? "Готово" : "Выбрать";
  selectionToggle.setAttribute("aria-pressed", String(selecting));
  batchPanel.hidden = !selecting;
  renderList();
});
selectVisible.addEventListener("click", () => {
  if (busy) return;
  const visible = Array.from(list.querySelectorAll(".np-note"), card => card.dataset.noteId);
  const deselect = visible.every(id => selectedNotes.has(id));
  for (const id of visible) {
    if (deselect) selectedNotes.delete(id);
    else selectedNotes.add(id);
  }
  syncSelection();
});
batchKind.addEventListener("change", () => {
  batchGroup.hidden = batchKind.value !== "move";
  batchPriority.hidden = batchKind.value !== "priority";
  syncSelection();
});
batchGroup.addEventListener("change", syncSelection);
batchApply.addEventListener("click", () => {
  if (batchApply.disabled) return;
  const ids = [...selectedNotes];
  if (batchKind.value === "move")
    void runBatch({ ids, action: "move", groupId: batchGroup.value === "ungrouped" ? null : batchGroup.value });
  else void runBatch({ ids, action: "priority", priority: batchPriority.value });
});
function deletionNotice(ids) {
  const warning = dirty && current && ids.includes(current.id)
    ? " В корзину попадёт сохранённая версия. Несохранённые изменения и новые вложения будут потеряны. Чтобы сохранить их, нажмите «Отмена» и сохраните карточку." : "";
  return "В корзине остаются только 5 последних удалённых заметок." + warning;
}
batchDelete.addEventListener("click", () => {
  if (batchDelete.disabled) return;
  const ids = [...selectedNotes];
  confirmRemoval("Переместить выбранные заметки в корзину?", `Выбрано: ${ids.length}. ${deletionNotice(ids)}`,
    () => applyBatch({ ids, action: "delete" }));
});

async function applyBatch(data) {
  const count = await request("changeNotes", data);
  const ids = new Set(data.ids);
  if (data.action === "delete") {
    notes = notes.filter(note => !ids.has(note.id));
    for (const id of ids) selectedNotes.delete(id);
    if (current && ids.has(current.id)) {
      select(notes[0] ?? null);
      await discardDraft();
      return count;
    }
  } else {
    const changes = data.action === "move" ? { groupId: data.groupId } : { priority: data.priority };
    notes = notes.map(note => ids.has(note.id) ? { ...note, ...changes } : note);
    if (current && ids.has(current.id)) {
      const updatingGroup = data.action === "move";
      const canUpdateField = updatingGroup
        ? fields.group.value === (current.groupId ?? "")
        : fields.priority.value === current.priority;
      current = { ...current, ...changes };
      if (canUpdateField) {
        if (updatingGroup) fields.group.value = data.groupId ?? "";
        else { fields.priority.value = data.priority; updateReminder(); }
        if (dirty) markDirty();
      }
    }
  }
  renderList();
  return count;
}

async function runBatch(data) {
  if (busy || !data.ids.length) return;
  busy = true;
  syncSelection();
  try {
    await applyBatch(data);
    listStatus();
  } catch (error) { listStatus(error); }
  finally { busy = false; syncSelection(); }
}

function renderGroupOptions(selected) {
  fields.group.replaceChildren(new Option("Без группы", ""));
  for (const group of groups) fields.group.add(new Option(group.name, group.id));
  fields.group.value = groups.some(group => group.id === selected) ? selected : "";
}

function updatePublication(note) {
  root.querySelector(".np-note-delete").hidden = !note;
  root.querySelector(".np-created").textContent = note?.created ? "Опубликовано " + displayDate(note.created) : "Новая задача";
}

function select(note) {
  ++revision;
  current = note;
  draftFiles = [...(note?.files || [])];
  fields.title.value = note?.title || "";
  fields.priority.value = note?.priority || "medium";
  renderGroupOptions(note?.groupId);
  const [day, localTime] = localInput(note?.deadline);
  fields.deadline.value = day;
  [fields.dueHour.value, fields.dueMinute.value] = localTime ? localTime.split(":") : ["", ""];
  fields.reminder.checked = Boolean(note?.reminder);
  fields.unit.value = note?.reminderUnit || "days";
  fields.amount.value = note?.reminderAmount || 1;
  editor.commands.setContent(editorDocument(note?.body), { emitUpdate: false });
  updatePublication(note);
  dirty = false;
  show();
  updateReminder();
  renderFiles();
  renderList();
}

async function openNote(note) {
  if (!ready || busy) return;
  if (dirty) {
    if (!window.confirm("Отказаться от изменений и открыть другую карточку?")) return;
    busy = true;
    form.inert = true;
    try { await discardDraft(); }
    catch (error) { report(error); return; }
    finally { busy = false; form.inert = false; syncSelection(); }
  }
  select(note);
  if (!note) fields.title.focus();
}

function restoreDraft(snapshot) {
  const draft = JSON.parse(snapshot);
  select(notes.find(note => note.id === draft.noteId) ?? null);
  fields.title.value = draft.title;
  renderGroupOptions(draft.groupId);
  fields.priority.value = labels[draft.priority] ? draft.priority : "medium";
  fields.deadline.value = draft.day;
  fields.dueHour.value = draft.hour;
  fields.dueMinute.value = draft.minute;
  fields.reminder.checked = draft.reminder === true;
  fields.amount.value = draft.amount;
  fields.unit.value = draft.unit;
  draftFiles = draft.files.filter(id => files.has(id));
  editor.commands.setContent(editorDocument(draft.body), { emitUpdate: false });
  dirty = true;
  updateReminder();
  renderFiles();
  show("Черновик восстановлен");
}
let editingGroup = null;
function editGroup(group = null) {
  editingGroup = group;
  groupEditor.querySelector("h2").textContent = group ? "Изменить группу" : "Новая группа";
  groupEditor.querySelector("input").value = group?.name || "";
  groupEditor.querySelector(".np-group-error").textContent = "";
  groupEditor.showModal();
  groupEditor.querySelector("input").select();
}

root.querySelector(".np-group-add").addEventListener("click", () => editGroup());
groupEditor.querySelector(".np-group-cancel").addEventListener("click", () => groupEditor.close());
groupEditor.querySelector("form").addEventListener("submit", async event => {
  event.preventDefault();
  const submit = groupEditor.querySelector('[type="submit"]');
  if (submit.disabled) return;
  submit.disabled = true;
  try {
    const saved = await request("saveGroup", { id: editingGroup?.id ?? null, name: groupEditor.querySelector("input").value });
    const index = groups.findIndex(group => group.id === saved.id);
    if (index < 0) groups.push(saved);
    else groups[index] = saved;
    renderGroupOptions(fields.group.value);
    renderList();
    groupEditor.close();
  } catch (error) { groupEditor.querySelector(".np-group-error").textContent = error.message; }
  finally { submit.disabled = false; }
});

let removal = null;
function confirmRemoval(title, explanation, operation) {
  if (busy) return;
  removal = operation;
  confirmDialog.querySelector("h2").textContent = title;
  confirmDialog.querySelector("p").textContent = explanation;
  confirmDialog.showModal();
  confirmDialog.querySelector(".np-confirm-cancel").focus();
}

confirmDialog.querySelector(".np-confirm-cancel").addEventListener("click", () => confirmDialog.close());
confirmDialog.querySelector("form").addEventListener("submit", async event => {
  event.preventDefault();
  if (busy || !removal) return;
  busy = true;
  form.inert = true;
  const action = removal;
  removal = null;
  confirmDialog.close();
  try { await action(); listStatus(); }
  catch (error) { listStatus(error); }
  finally { form.inert = false; busy = false; syncSelection(); }
});
function removeNote(id) {
  if (!id) return;
  confirmRemoval("Переместить заметку в корзину?", deletionNotice([id]), async () => {
    await request("deleteNote", id);
    notes = notes.filter(note => note.id !== id);
    selectedNotes.delete(id);
    if (current?.id === id) {
      select(notes[0] ?? null);
      await discardDraft();
    }
    else renderList();
  });
}
root.querySelector(".np-note-delete").addEventListener("click", () => removeNote(current?.id));

async function showTrash() {
  const content = trashDialog.querySelector(".np-trash-body");
  const status = trashDialog.querySelector(".np-trash-status");
  status.textContent = "";
  const discarded = await request("readTrash");
  content.replaceChildren();
  if (!discarded.length) content.textContent = "Корзина пуста.";
  for (const entry of discarded) {
    const row = document.createElement("div");
    row.className = "np-trash-row";
    const title = document.createElement("span");
    title.textContent = entry.note.title;
    const restore = button("Восстановить", "np-trash-restore");
    restore.addEventListener("click", async () => {
      if (busy) return;
      busy = restore.disabled = true;
      try {
        const restored = await request("restoreNote", entry.note.id);
        notes.unshift(restored);
        renderList();
        await showTrash();
        trashDialog.querySelector(".np-trash-close").focus();
      } catch (error) { status.textContent = error.message; }
      finally { busy = restore.disabled = false; syncSelection(); }
    });
    row.append(title, restore);
    content.append(row);
  }
}

root.querySelector(".np-trash-open").addEventListener("click", async () => {
  if (busy || trashDialog.open) return;
  try { await showTrash(); trashDialog.showModal(); }
  catch (error) { listStatus(error); }
});
trashDialog.querySelector(".np-trash-close").addEventListener("click", () => trashDialog.close());

function resizeImage(next, x, y) {
  if (!viewImage.naturalWidth || !viewStage.clientWidth) return;
  const old = viewImage.getBoundingClientRect();
  const stage = viewStage.getBoundingClientRect();
  const pointerX = x ?? stage.left + stage.width / 2;
  const pointerY = y ?? stage.top + stage.height / 2;
  const anchor = (coordinate, start, span) => span ? Math.max(0, Math.min(1, (coordinate - start) / span)) : 0.5;
  const anchorX = anchor(pointerX, old.left, old.width);
  const anchorY = anchor(pointerY, old.top, old.height);
  const fit = Math.min(viewStage.clientWidth / viewImage.naturalWidth,
    viewStage.clientHeight / viewImage.naturalHeight, 1);
  viewZoom = Math.max(1, Math.min(5, next));
  viewImage.style.width = Math.round(viewImage.naturalWidth * fit * viewZoom) + "px";
  viewImage.style.height = Math.round(viewImage.naturalHeight * fit * viewZoom) + "px";
  const changed = viewImage.getBoundingClientRect();
  viewStage.scrollLeft += changed.left + changed.width * anchorX - pointerX;
  viewStage.scrollTop += changed.top + changed.height * anchorY - pointerY;
  viewer.querySelector('[data-zoom="fit"]').textContent = Math.round(viewZoom * 100) + "%";
}

viewImage.addEventListener("load", () => resizeImage(1));
viewer.addEventListener("wheel", event => {
  if (!event.ctrlKey) return;
  event.preventDefault();
  event.stopPropagation();
  const amount = Math.sign(event.deltaY);
  if (amount) resizeImage(viewZoom * (amount > 0 ? 1 / 1.15 : 1.15), event.clientX, event.clientY);
}, { passive: false });
viewer.querySelectorAll("[data-zoom]").forEach(control => control.addEventListener("click", () => {
  const direction = control.dataset.zoom;
  resizeImage(direction === "fit" ? 1 : viewZoom * (direction === "in" ? 1.25 : 0.8));
}));
function viewAction(selector, action) {
  const control = viewer.querySelector(selector);
  control.addEventListener("click", async () => {
    if (!viewedFile || control.disabled) return;
    control.disabled = true;
    const snapshot = viewedFile;
    viewStatus.textContent = "";
    try {
      const message = await action(snapshot);
      if (viewedFile === snapshot) viewStatus.textContent = message || "";
    } catch (error) {
      if (viewedFile === snapshot) viewStatus.textContent = error.message || "Операция не выполнена.";
    } finally { control.disabled = false; }
  });
}
viewAction(".np-view-export", async file => await request("export", file.id) ? "Файл сохранён" : "");
viewAction(".np-view-system", async file => { await request("openFile", file.id); });
viewAction(".np-view-copy", async file => {
  if (!await request("copyPicture", file.id)) {
    if (viewedFile !== file || !viewImage.naturalWidth) return "";
    const canvas = document.createElement("canvas");
    const scale = Math.min(1, 2000 / Math.max(viewImage.naturalWidth, viewImage.naturalHeight));
    canvas.width = Math.max(1, Math.round(viewImage.naturalWidth * scale));
    canvas.height = Math.max(1, Math.round(viewImage.naturalHeight * scale));
    const context = canvas.getContext("2d");
    if (!context) throw new Error("Не удалось подготовить изображение.");
    context.drawImage(viewImage, 0, 0, canvas.width, canvas.height);
    try {
      const base64 = canvas.toDataURL("image/png").split(",")[1];
      await request("copyRaster", { id: file.id, base64 });
    } finally { canvas.width = canvas.height = 0; }
  }
  return "Изображение скопировано";
});
const viewObserver = new ResizeObserver(() => {
  if (viewer.open) resizeImage(viewZoom);
});
viewObserver.observe(viewStage);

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
    const previewable = Boolean(file.imageType);
    const action = button(file.name, previewable ? "np-thumb" : "np-file");
    if (previewable) {
      const thumbnail = document.createElement("img");
      thumbnail.src = picturePath(id, true);
      thumbnail.alt = "";
      thumbnail.loading = "lazy";
      thumbnail.decoding = "async";
      thumbnail.addEventListener("error", () => thumbnail.remove(), { once: true });
      const caption = document.createElement("span");
      caption.textContent = file.name;
      action.replaceChildren(thumbnail, caption);
    }
    action.setAttribute("aria-label", (previewable ? "Открыть изображение " : "Открыть в Windows ") + file.name);
    action.addEventListener("click", () => {
      if (!previewable) { request("openFile", id).catch(report); return; }
      viewedFile = file;
      viewStatus.textContent = "";
      viewer.querySelector(".np-view-title").textContent = file.name;
      viewImage.alt = file.name;
      viewer.showModal();
      viewImage.src = picturePath(id);
    });
    const remove = button("×", "np-remove");
    remove.setAttribute("aria-label", "Убрать " + file.name);
    remove.addEventListener("click", () => {
      draftFiles = draftFiles.filter(value => value !== id);
      markDirty();
      renderFiles();
    });
    row.append(action, remove);
    if (!previewable) {
      const saveCopy = button("↓", "np-file-save");
      saveCopy.setAttribute("aria-label", "Сохранить копию " + file.name);
      saveCopy.addEventListener("click", () => request("export", id).then(saved => { if (saved) show("Файл сохранён"); }).catch(report));
      row.insertBefore(saveCopy, remove);
    }
    (previewable ? pictures : other).append(row);
  }
}

function appendFiles(attachments, expectedRevision) {
  for (const file of attachments) {
    files.set(file.id, file);
    if (expectedRevision === revision && draftFiles.length < limits.count) {
      draftFiles.push(file.id);
      markDirty();
    }
  }
  renderFiles();
}

async function attachFiles(list) {
  if (!ready || busy) return;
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
  finally { busy = false; syncSelection(); }
}

root.querySelector(".np-file").addEventListener("click", async () => {
  if (!ready || busy) return;
  busy = true;
  try {
    const picked = await request("pick");
    appendFiles(picked.files, revision);
    show(picked.errors.length ? picked.errors.join("\n") : draftFiles.length === limits.count ? "Достигнут предел числа вложений в задаче." : "");
  } catch (error) { report(error); }
  finally { busy = false; syncSelection(); }
});
root.querySelector(".np-add").addEventListener("click", () => openNote(null));
viewer.querySelector(".np-view-close").addEventListener("click", () => viewer.close());
viewer.addEventListener("close", () => {
  // dialog.close() queues its event. A subsequent open may already own the image.
  if (viewer.open) return;
  viewZoom = 1;
  viewedFile = null;
  viewStatus.textContent = "";
  viewImage.removeAttribute("src");
  viewImage.removeAttribute("style");
  viewStage.scrollTo(0, 0);
  viewer.querySelector('[data-zoom="fit"]').textContent = "100%";
});
viewImage.addEventListener("error", () => {
  if (viewer.open) { viewer.close(); show("Не удалось открыть изображение."); }
});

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

form.addEventListener("input", () => { markDirty(); updateReminder(); });
form.addEventListener("submit", async event => {
  event.preventDefault();
  if (!ready || busy) return;
  const { deadline, time } = updateReminder();
  if ((fields.deadline.value && !deadline) || (fields.reminder.checked && deadline && !time)) {
    show("Проверьте время дедлайна и интервал напоминания.");
    return;
  }
  const active = document.activeElement;
  const savingChange = draftChange;
  busy = true;
  form.inert = true;
  show("Сохранение…");
  try {
    const saved = await request("save", {
      id: current?.id ?? null,
      title: fields.title.value,
      body: JSON.stringify(editor.getJSON()),
      priority: fields.priority.value,
      groupId: fields.group.value || null,
      deadline: deadline?.toISOString() ?? null,
      reminder: time?.toISOString() ?? null,
      files: [...draftFiles],
      reminderAmount: Number.isInteger(fields.amount.valueAsNumber) && fields.amount.valueAsNumber >= 1 && fields.amount.valueAsNumber <= 365 ? fields.amount.valueAsNumber : 1,
      reminderUnit: fields.unit.value
    });
    const index = notes.findIndex(note => note.id === saved.id);
    if (index < 0) notes.unshift(saved);
    else notes[index] = saved;
    if (draftChange !== savingChange) {
      // Input already in flight (for example during IME composition) can arrive after the form is locked.
      current = saved;
      updatePublication(saved);
      renderList();
      markDirty();
      show("Заметка сохранена. Новые изменения остаются в черновике.");
      return;
    }
    select(saved);
    try {
      await discardDraft();
      show("Сохранено");
    } catch (error) {
      show("Заметка сохранена, но не удалось удалить черновик. " + error.message);
    }
  } catch (error) { report(error); }
  finally {
    busy = false;
    form.inert = false;
    syncSelection();
    if (form.contains(active) && document.activeElement === document.body) active.focus({ preventScroll: true });
  }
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
  clearTimeout(tabDeadlineTimer);
  clearTimeout(draftTimer);
  observer.disconnect();
  viewObserver.disconnect();
  bridge?.removeEventListener("message", accept);
  for (const pending of requests.values()) clearTimeout(pending.timeout);
  requests.clear();
  editor.destroy();
}, { once: true });

request("read").then(async state => {
  notes = state.notes;
  groups = state.groups;
  state.attachments.forEach(file => files.set(file.id, file));
  preferredSplit = state.split;
  resize(preferredSplit);
  try {
    storedDraft = await request("readDraft");
    if (storedDraft) restoreDraft(storedDraft);
    else select(notes[0] ?? null);
  } catch (error) {
    select(notes[0] ?? null);
    show("Не удалось восстановить черновик. " + error.message);
  } finally {
    ready = true;
    form.inert = false;
  }
}).catch(report);

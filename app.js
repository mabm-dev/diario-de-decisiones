const feedback = document.querySelector("#feedback");
const search = document.querySelector("#search");
const repoFilter = document.querySelector("#repo-filter");
const statusFilter = document.querySelector("#status-filter");
const load = document.querySelector("#load");
const newCardBtn = document.querySelector("#new-card");
const importForm = document.querySelector("#import");
const importBackupBtn = document.querySelector("#import-backup-btn");
const importBackupFile = document.querySelector("#import-backup-file");
const draftsCount = document.querySelector("#drafts-count");
const publishedCount = document.querySelector("#published-count");

let publishedCards = [];
let confirmModelLoad = true;
const draftEdits = new Map();
const openDetails = new Set();

function element(tag, text, className = "") {
  const node = document.createElement(tag);
  node.textContent = text;
  if (className) node.className = className;
  return node;
}

async function request(method, data, path = "/api/cards") {
  const options = { method };
  if (data !== undefined) {
    options.headers = { "Content-Type": "application/json" };
    options.body = JSON.stringify(data);
  }
  const response = await fetch(path, options);
  const raw = await response.text();
  let result = null;
  if (raw) {
    try {
      result = JSON.parse(raw);
    } catch {
      result = null;
    }
  }
  if (!response.ok) {
    throw new Error(result?.error || `Error HTTP ${response.status}.`);
  }
  return result;
}

function githubLink(url, label) {
  const link = element("a", label);
  try {
    const target = new URL(url);
    if (target.origin === "https://github.com") {
      link.href = target.href;
      link.target = "_blank";
      link.rel = "noopener noreferrer";
    }
  } catch {
    // Keep non-clickable text if URL is malformed.
  }
  return link;
}

function showEvidence(container, evidence, onRemove = null) {
  container.replaceChildren();
  if (!evidence.length) return;
  container.append(element("p", "Mensajes citados"));
  const list = element("ul", "", "evidence-list");
  evidence.forEach((url, index) => {
    const item = element("li", "");
    const row = element("span", "", "evidence-item");
    row.append(githubLink(url, `Abrir fuente ${index + 1} en GitHub`));
    if (onRemove) {
      const remove = element("button", "Quitar", "secondary small");
      remove.type = "button";
      remove.addEventListener("click", () => onRemove(url));
      row.append(remove);
    }
    item.append(row);
    list.append(item);
  });
  container.append(list);
}

function sourceDetails(cardId, source, evidenceController = null) {
  const details = element("details", "");
  if (openDetails.has(cardId)) details.open = true;
  details.addEventListener("toggle", () => {
    if (details.open) openDetails.add(cardId);
    else openDetails.delete(cardId);
  });

  const label = source.url ? (source.repo || "Conversación de GitHub") : "Conversación de demo";
  details.append(element("summary", `${label} · ${source.tipo} #${source.numero}`));
  if (source.url) details.append(githubLink(source.url, "Abrir hilo original"));
  const messages = element("ol", "");
  for (const message of source.mensajes) {
    if (typeof message === "string") {
      messages.append(element("li", message));
      continue;
    }
    const item = element("li", "");
    const header = element("div", "", "message-header");
    header.append(githubLink(message.url, message.author || "GitHub"));
    if (message.event) header.append(document.createTextNode(` · ${message.event}`));
    if (message.date) header.append(document.createTextNode(` · ${message.date.slice(0, 16).replace("T", " ")}`));
    if (evidenceController && message.url) {
      const toggleLabel = element("label", "", "cite-toggle");
      const checkbox = element("input", "");
      checkbox.type = "checkbox";
      checkbox.dataset.evidenceUrl = message.url;
      checkbox.checked = evidenceController.has(message.url);
      checkbox.addEventListener("change", () => {
        evidenceController.toggle(message.url, checkbox.checked);
      });
      toggleLabel.append(checkbox, document.createTextNode("Citar"));
      header.append(toggleLabel);
    }
    item.append(header);
    if (message.text) item.append(element("p", message.text));
    messages.append(item);
  }
  details.append(messages);
  return details;
}

function field(labelText, control) {
  const label = element("label", labelText);
  label.append(control);
  return label;
}

function statusBadge(status) {
  return element("span", status, `badge badge-${status}`);
}

async function save(data, message) {
  try {
    await request("PUT", data);
    draftEdits.delete(data.id);
    await refresh();
    feedback.textContent = message;
    return true;
  } catch (error) {
    feedback.textContent = error.message;
    return false;
  }
}

async function removeCard(cardId) {
  try {
    await request("DELETE", { id: cardId });
    draftEdits.delete(cardId);
    openDetails.delete(cardId);
    await refresh();
    feedback.textContent = "Ficha eliminada.";
  } catch (error) {
    feedback.textContent = error.message;
  }
}

function draftCard(card) {
  const savedDraft = draftEdits.get(card.id);
  const initial = savedDraft || {
    title: card.title,
    reason: card.reason,
    status: card.status,
    tags: (card.tags || []).join(", "),
    evidence: [...card.evidence],
  };

  const article = element("article", "");
  const form = element("form", "");
  const title = element("input", "");
  title.value = initial.title;
  title.required = true;
  title.maxLength = 200;

  const reason = element("textarea", "");
  reason.value = initial.reason;
  reason.rows = 3;
  reason.maxLength = 4000;

  const status = element("select", "");
  for (const value of ["confirmada", "pendiente", "obsoleta"]) status.append(new Option(value, value));
  status.value = initial.status;

  const tagsInput = element("input", "");
  tagsInput.value = initial.tags;
  tagsInput.maxLength = 200;
  tagsInput.placeholder = "arquitectura, bd, ci";

  let evidence = [...initial.evidence];
  const citations = element("div", "");

  function recordEdits() {
    draftEdits.set(card.id, {
      title: title.value,
      reason: reason.value,
      status: status.value,
      tags: tagsInput.value,
      evidence: [...evidence],
    });
  }

  function syncEvidenceUI() {
    const allowed = new Set(evidence);
    showEvidence(citations, evidence, card.source.url ? (url) => setEvidenceUrl(url, false) : null);
    for (const checkbox of article.querySelectorAll("input[data-evidence-url]")) {
      checkbox.checked = allowed.has(checkbox.dataset.evidenceUrl);
    }
  }

  function setEvidenceUrl(url, included) {
    if (included) {
      if (!evidence.includes(url)) evidence = [...evidence, url];
    } else {
      evidence = evidence.filter((item) => item !== url);
    }
    recordEdits();
    syncEvidenceUI();
  }

  title.addEventListener("input", recordEdits);
  reason.addEventListener("input", recordEdits);
  status.addEventListener("change", recordEdits);
  tagsInput.addEventListener("input", recordEdits);

  const saveButton = element("button", "Guardar borrador", "secondary");
  const publishButton = element("button", "Publicar");
  const generate = element("button", "Proponer ficha con IA", "secondary");
  const deleteButton = element("button", "Eliminar", "danger");
  deleteButton.type = "button";

  const controls = [saveButton, publishButton, deleteButton];
  const actions = element("div", "", "actions");
  actions.append(saveButton, publishButton);

  if (card.source.url) {
    generate.type = "button";
    const refreshThreadBtn = element("button", "Actualizar hilo", "secondary");
    refreshThreadBtn.type = "button";
    controls.push(generate, refreshThreadBtn);
    refreshThreadBtn.addEventListener("click", async () => {
      controls.forEach((btn) => { btn.disabled = true; });
      feedback.textContent = "Actualizando hilo desde GitHub…";
      try {
        await request("POST", { id: card.id }, "/api/refresh");
        await refresh();
        feedback.textContent = "Hilo actualizado desde GitHub.";
      } catch (error) {
        feedback.textContent = error.message;
      } finally {
        controls.forEach((btn) => { btn.disabled = false; });
      }
    });
    generate.addEventListener("click", async () => {
      if (
        confirmModelLoad &&
        !window.confirm(
          "Comprueba en el panel que la torre está libre y tiene RAM y VRAM disponibles. " +
          "¿Autorizas usar la GPU para esta ficha, incluso si hay que cargar el modelo?"
        )
      ) {
        return;
      }
      controls.forEach((btn) => { btn.disabled = true; });
      feedback.textContent = "Generando una propuesta…";
      try {
        const proposal = await request("POST", { id: card.id, allow_model_load: true }, "/api/propose");
        title.value = proposal.title;
        reason.value = proposal.reason;
        status.value = proposal.status;
        evidence = [...proposal.evidence];
        recordEdits();
        syncEvidenceUI();
        feedback.textContent = "Propuesta lista para revisar y guardar.";
      } catch (error) {
        feedback.textContent = error.message;
      } finally {
        controls.forEach((btn) => { btn.disabled = false; });
      }
    });
    actions.append(generate, refreshThreadBtn);
  }

  deleteButton.addEventListener("click", async () => {
    if (!window.confirm("¿Eliminar esta ficha?")) return;
    controls.forEach((btn) => { btn.disabled = true; });
    try {
      await removeCard(card.id);
    } finally {
      controls.forEach((btn) => { btn.disabled = false; });
    }
  });
  actions.append(deleteButton);

  form.append(
    field("Decisión", title),
    field("Motivo", reason),
    field("Estado", status),
    field("Etiquetas (separadas por comas)", tagsInput),
    actions
  );

  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const published = event.submitter === publishButton;
    const tags = tagsInput.value.split(/[,;\n]/).map((t) => t.trim()).filter(Boolean);
    const data = {
      id: card.id,
      title: title.value,
      reason: reason.value,
      status: status.value,
      published,
      tags,
      evidence,
    };
    controls.forEach((btn) => { btn.disabled = true; });
    try {
      await save(data, published ? "Ficha publicada." : "Borrador guardado.");
    } finally {
      controls.forEach((btn) => { btn.disabled = false; });
    }
  });

  const evidenceController = card.source.url
    ? {
        has: (url) => evidence.includes(url),
        toggle: (url, checked) => setEvidenceUrl(url, checked),
      }
    : null;

  article.append(form, citations, sourceDetails(card.id, card.source, evidenceController));
  syncEvidenceUI();
  return article;
}

function downloadAdr(card) {
  const slug = card.title.normalize("NFD").replace(/\p{Diacritic}/gu, "").toLowerCase()
    .replace(/[^a-z0-9]+/g, "-").replace(/^-|-$/g, "").slice(0, 50) || "decision";
  const lines = [
    `# ${card.id}. ${card.title}`,
    "",
    `- **Estado**: ${card.status}`,
    ...(card.superseded_by ? [`- **Sustituida por**: #${card.superseded_by}`] : []),
    ...(card.source.repo ? [`- **Repositorio**: ${card.source.repo}`] : []),
    ...((card.tags || []).length ? [`- **Etiquetas**: ${card.tags.join(", ")}`] : []),
    ...(card.source.url ? [`- **Hilo original**: ${card.source.url}`] : []),
    ...(card.updated_at ? [`- **Actualizada**: ${card.updated_at}`] : []),
    "",
    "## Motivo",
    "",
    card.reason || "_Sin motivo registrado en la conversación._",
    "",
    "## Evidencia",
    "",
    ...(card.evidence.length ? card.evidence.map((u) => `- ${u}`) : ["_Sin citas registradas._"]),
    "",
  ];
  const blob = new Blob([lines.join("\n")], { type: "text/markdown;charset=utf-8" });
  const link = document.createElement("a");
  link.href = URL.createObjectURL(blob);
  link.download = `${String(card.id).padStart(4, "0")}-${slug}.md`;
  link.click();
  URL.revokeObjectURL(link.href);
}

function publishedCard(card) {
  const article = element("article", "");
  const edit = element("button", "Volver a borrador", "secondary");
  edit.type = "button";
  edit.addEventListener("click", async () => {
    edit.disabled = true;
    try {
      await save(
        {
          id: card.id,
          title: card.title,
          reason: card.reason,
          status: card.status,
          published: false,
          tags: card.tags || [],
          evidence: card.evidence,
        },
        "Ficha devuelta a revisión."
      );
    } finally {
      edit.disabled = false;
    }
  });
  const exportAdr = element("button", "Exportar ADR (.md)", "secondary");
  exportAdr.type = "button";
  exportAdr.addEventListener("click", () => downloadAdr(card));
  article.append(element("h3", card.title), statusBadge(card.status));
  if (card.superseded_by) {
    article.append(element("p", `Sustituida por la ficha #${card.superseded_by}`));
  }
  if ((card.tags || []).length) {
    const tagWrap = element("div", "");
    for (const tag of card.tags) tagWrap.append(element("span", `#${tag}`, "tag-pill"));
    article.append(tagWrap);
  }
  if (card.reason) article.append(element("p", card.reason));
  const citations = element("div", "");
  showEvidence(citations, card.evidence);
  const actions = element("div", "", "actions");
  actions.append(edit, exportAdr);
  article.append(citations, sourceDetails(card.id, card.source), actions);
  return article;
}

function syncRepoFilterOptions() {
  const previous = repoFilter.value;
  const repos = [...new Set(publishedCards.map((c) => c.source.repo || "demo"))].sort();
  repoFilter.replaceChildren(new Option("Todos los repos", ""));
  for (const repo of repos) repoFilter.append(new Option(repo, repo));
  repoFilter.value = repos.includes(previous) ? previous : "";
}

function renderPublished() {
  const normalize = (value) => value.normalize("NFD").replace(/\p{Diacritic}/gu, "").toLowerCase();
  const terms = normalize(search.value.trim()).split(/\s+/).filter(Boolean);
  const requiredStatus = statusFilter.value;
  const requiredRepo = repoFilter.value;
  const matches = publishedCards.filter((card) => {
    if (requiredStatus && card.status !== requiredStatus) return false;
    if (requiredRepo && (card.source.repo || "demo") !== requiredRepo) return false;
    const text = normalize(`${card.title} ${card.reason} ${card.status} ${card.source.repo || ""} ${(card.tags || []).join(" ")}`);
    return terms.every((term) => text.includes(term));
  });
  publishedCount.textContent = matches.length === publishedCards.length
    ? `(${publishedCards.length})`
    : `(${matches.length} de ${publishedCards.length})`;
  document.querySelector("#published").replaceChildren(
    ...(matches.length ? matches.map(publishedCard) : [element("p", "Sin fichas publicadas que coincidan.")])
  );
}

async function refresh() {
  const cards = await request("GET");
  const drafts = cards.filter((card) => !card.published);
  publishedCards = cards.filter((card) => card.published);
  const draftIds = new Set(drafts.map((card) => card.id));
  for (const id of draftEdits.keys()) {
    if (!draftIds.has(id)) draftEdits.delete(id);
  }
  draftsCount.textContent = `(${drafts.length})`;
  document.querySelector("#drafts").replaceChildren(
    ...(drafts.length ? drafts.map(draftCard) : [element("p", "Sin fichas por revisar.")])
  );
  syncRepoFilterOptions();
  renderPublished();
}

load.addEventListener("click", async () => {
  load.disabled = true;
  try {
    await request("POST");
    await refresh();
    feedback.textContent = "Conversaciones de demo cargadas.";
  } catch (error) {
    feedback.textContent = error.message;
  } finally {
    load.disabled = false;
  }
});

newCardBtn.addEventListener("click", async () => {
  const title = window.prompt("Título breve de la nueva decisión:");
  if (!title || !title.trim()) return;
  newCardBtn.disabled = true;
  try {
    await request("POST", { title: title.trim(), status: "pendiente" }, "/api/cards/new");
    await refresh();
    feedback.textContent = "Nueva ficha manual creada en «Por revisar».";
  } catch (error) {
    feedback.textContent = error.message;
  } finally {
    newCardBtn.disabled = false;
  }
});

importForm.addEventListener("submit", async (event) => {
  event.preventDefault();
  const input = document.querySelector("#github-url");
  const button = importForm.querySelector("button");
  button.disabled = true;
  feedback.textContent = "Importando la conversación…";
  try {
    await request("POST", { url: input.value }, "/api/import");
    await refresh();
    input.value = "";
    feedback.textContent = "Conversación importada.";
  } catch (error) {
    feedback.textContent = error.message;
  } finally {
    button.disabled = false;
  }
});

importBackupBtn.addEventListener("click", () => importBackupFile.click());
importBackupFile.addEventListener("change", async () => {
  const file = importBackupFile.files?.[0];
  importBackupFile.value = "";
  if (!file) return;
  importBackupBtn.disabled = true;
  feedback.textContent = "Importando copia JSON…";
  try {
    const parsed = JSON.parse(await file.text());
    const result = await request("POST", parsed, "/api/import-backup");
    await refresh();
    feedback.textContent = `Copia importada (${result.imported} fichas).`;
  } catch (error) {
    feedback.textContent = error.message;
  } finally {
    importBackupBtn.disabled = false;
  }
});

search.addEventListener("input", renderPublished);
repoFilter.addEventListener("change", renderPublished);
statusFilter.addEventListener("change", renderPublished);
request("GET", undefined, "/api/config")
  .then((config) => {
    if (config && typeof config.confirm_model_load === "boolean") {
      confirmModelLoad = config.confirm_model_load;
    }
  })
  .catch(() => {});
refresh().catch((error) => { feedback.textContent = error.message; });

const feedback = document.querySelector("#feedback");
const search = document.querySelector("#search");
const load = document.querySelector("#load");
const importForm = document.querySelector("#import");
let publishedCards = [];

function element(tag, text) {
  const node = document.createElement(tag);
  node.textContent = text;
  return node;
}

async function request(method, data, path = "/api/cards") {
  const options = { method };
  if (data) {
    options.headers = { "Content-Type": "application/json" };
    options.body = JSON.stringify(data);
  }
  const response = await fetch(path, options);
  const result = await response.json();
  if (!response.ok) throw new Error(result.error);
  return result;
}

function githubLink(url, label) {
  const link = element("a", label);
  const target = new URL(url);
  if (target.origin === "https://github.com") link.href = target.href;
  return link;
}

function showEvidence(container, evidence) {
  container.replaceChildren();
  if (!evidence.length) return;
  container.append(element("p", "Mensajes citados"));
  const list = element("ul", "");
  evidence.forEach((url, index) => {
    const item = element("li", "");
    item.append(githubLink(url, `Abrir fuente ${index + 1} en GitHub`));
    list.append(item);
  });
  container.append(list);
}

function sourceDetails(source) {
  const details = element("details", "");
  const label = source.url ? "Conversación de GitHub" : "Conversación de demo";
  details.append(element("summary", `${label} · ${source.tipo} #${source.numero}`));
  if (source.url) details.append(githubLink(source.url, "Abrir hilo original"));
  const messages = element("ol", "");
  for (const message of source.mensajes) {
    if (typeof message === "string") {
      messages.append(element("li", message));
      continue;
    }
    const item = element("li", "");
    item.append(githubLink(message.url, message.author || "GitHub"));
    if (message.event) item.append(document.createTextNode(` · ${message.event}`));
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

async function save(data, message) {
  try {
    await request("PUT", data);
    await refresh();
    feedback.textContent = message;
  } catch (error) {
    feedback.textContent = error.message;
  }
}

function draftCard(card) {
  const article = element("article", "");
  const form = element("form", "");
  const title = element("input", "");
  title.value = card.title;
  title.required = true;
  title.maxLength = 200;
  const reason = element("textarea", "");
  reason.value = card.reason;
  reason.rows = 3;
  reason.maxLength = 4000;
  const status = element("select", "");
  for (const value of ["confirmada", "pendiente"]) status.append(new Option(value, value));
  status.value = card.status;
  const saveButton = element("button", "Guardar borrador");
  const publishButton = element("button", "Publicar");
  let evidence = card.evidence;
  const citations = element("div", "");
  showEvidence(citations, evidence);
  form.append(field("Decisión", title), field("Motivo", reason), field("Estado", status),
    saveButton, publishButton);
  const generate = element("button", "Proponer ficha con IA");
  if (card.source.url) {
    generate.type = "button";
    generate.addEventListener("click", async () => {
      if (!window.confirm("Comprueba en el panel que la torre está libre y tiene RAM y VRAM disponibles. ¿Autorizas usar la GPU para esta ficha, incluso si hay que cargar el modelo?")) return;
      generate.disabled = saveButton.disabled = publishButton.disabled = true;
      feedback.textContent = "Generando una propuesta…";
      try {
        const proposal = await request("POST", { id: card.id, allow_model_load: true }, "/api/propose");
        title.value = proposal.title;
        reason.value = proposal.reason;
        status.value = proposal.status;
        evidence = proposal.evidence;
        showEvidence(citations, evidence);
        feedback.textContent = "Propuesta lista para revisar y guardar.";
      } catch (error) {
        feedback.textContent = error.message;
      } finally {
        generate.disabled = saveButton.disabled = publishButton.disabled = false;
      }
    });
    form.append(generate);
  }
  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const published = event.submitter === publishButton;
    const data = { id: card.id, title: title.value, reason: reason.value, status: status.value, published, evidence };
    generate.disabled = saveButton.disabled = publishButton.disabled = true;
    try {
      await save(data, published ? "Ficha publicada." : "Borrador guardado.");
    } finally {
      generate.disabled = saveButton.disabled = publishButton.disabled = false;
    }
  });
  article.append(form, citations, sourceDetails(card.source));
  return article;
}

function publishedCard(card) {
  const article = element("article", "");
  const edit = element("button", "Volver a borrador");
  edit.type = "button";
  edit.addEventListener("click", () => save({ ...card, published: false }, "Ficha devuelta a revisión."));
  article.append(element("h3", card.title), element("p", `Estado: ${card.status}`));
  if (card.reason) article.append(element("p", card.reason));
  const citations = element("div", "");
  showEvidence(citations, card.evidence);
  article.append(citations, sourceDetails(card.source), edit);
  return article;
}

function renderPublished() {
  const normalize = (value) => value.normalize("NFD").replace(/\p{Diacritic}/gu, "").toLowerCase();
  const terms = normalize(search.value.trim()).split(/\s+/);
  const matches = publishedCards.filter((card) => {
    const text = normalize(`${card.title} ${card.reason} ${card.status}`);
    return terms.every((term) => text.includes(term));
  });
  document.querySelector("#published").replaceChildren(
    ...(matches.length ? matches.map(publishedCard) : [element("p", "Sin fichas publicadas que coincidan.")])
  );
}

async function refresh() {
  const cards = await request("GET");
  const drafts = cards.filter((card) => !card.published);
  publishedCards = cards.filter((card) => card.published);
  document.querySelector("#drafts").replaceChildren(
    ...(drafts.length ? drafts.map(draftCard) : [element("p", "Sin fichas por revisar.")])
  );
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

search.addEventListener("input", renderPublished);
refresh().catch((error) => { feedback.textContent = error.message; });

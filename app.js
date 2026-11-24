const feedback = document.querySelector("#feedback");
const search = document.querySelector("#search");
const load = document.querySelector("#load");
let publishedCards = [];

function element(tag, text) {
  const node = document.createElement(tag);
  node.textContent = text;
  return node;
}

async function request(method, data) {
  const options = { method };
  if (data) {
    options.headers = { "Content-Type": "application/json" };
    options.body = JSON.stringify(data);
  }
  const response = await fetch("/api/cards", options);
  const result = await response.json();
  if (!response.ok) throw new Error(result.error);
  return result;
}

function sourceDetails(source) {
  const details = element("details", "");
  details.append(element("summary", `Conversación de demo · ${source.tipo} #${source.numero}`));
  const messages = element("ol", "");
  for (const message of source.mensajes) messages.append(element("li", message));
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
  form.append(field("Decisión", title), field("Motivo", reason), field("Estado", status),
    saveButton, publishButton);
  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const published = event.submitter === publishButton;
    const data = { id: card.id, title: title.value, reason: reason.value, status: status.value, published };
    saveButton.disabled = publishButton.disabled = true;
    try {
      await save(data, published ? "Ficha publicada." : "Borrador guardado.");
    } finally {
      saveButton.disabled = publishButton.disabled = false;
    }
  });
  article.append(form, sourceDetails(card.source));
  return article;
}

function publishedCard(card) {
  const article = element("article", "");
  const edit = element("button", "Volver a borrador");
  edit.type = "button";
  edit.addEventListener("click", () => save({ ...card, published: false }, "Ficha devuelta a revisión."));
  article.append(element("h3", card.title), element("p", `Estado: ${card.status}`));
  if (card.reason) article.append(element("p", card.reason));
  article.append(sourceDetails(card.source), edit);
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

search.addEventListener("input", renderPublished);
refresh().catch((error) => { feedback.textContent = error.message; });

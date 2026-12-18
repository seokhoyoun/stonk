// Just enough of a DOM for status-view.js's render() under node. Text only: there is no
// HTML parser here, so anything that would need innerHTML fails the tests.
class Node {
  constructor(doc) {
    this.ownerDocument = doc;
    this.childNodes = [];
  }
  append(...nodes) {
    for (const n of nodes) this.childNodes.push(typeof n === "string" ? this.ownerDocument.createTextNode(n) : n);
  }
  replaceChildren(...nodes) {
    this.childNodes = [];
    this.append(...nodes);
  }
  get textContent() {
    return this.childNodes.map((c) => c.textContent).join("");
  }
}

class Text extends Node {
  constructor(doc, text) {
    super(doc);
    this.text = text;
  }
  get textContent() {
    return this.text;
  }
}

class Element extends Node {
  constructor(doc, tag, namespace = null) {
    super(doc);
    this.tagName = namespace ? tag : tag.toUpperCase(); // SVG keeps its case, as in a browser
    this.namespaceURI = namespace;
    this.attributes = {};
    this.className = "";
    this.listeners = {};
  }
  setAttribute(name, value) {
    this.attributes[name] = String(value);
    if (name === "class") this.className = String(value);
  }
  removeAttribute(name) {
    delete this.attributes[name];
    if (name === "class") this.className = "";
  }
  getAttribute(name) {
    return name in this.attributes ? this.attributes[name] : null;
  }
  addEventListener(type, listener) {
    (this.listeners[type] ||= []).push(listener);
  }
  /** Calls the listeners of one event type, as a pointer or a tap would. */
  fire(type) {
    for (const listener of this.listeners[type] || []) listener({ type, target: this });
  }
  /** All descendants (elements only) matching a predicate. */
  findAll(predicate, found = []) {
    for (const c of this.childNodes) {
      if (c instanceof Element) {
        if (predicate(c)) found.push(c);
        c.findAll(predicate, found);
      }
    }
    return found;
  }
}

export function fakeDocument() {
  const doc = {
    createElement: (tag) => new Element(doc, tag),
    createElementNS: (namespace, tag) => new Element(doc, tag, namespace),
    createTextNode: (text) => new Text(doc, text),
  };
  return doc;
}

/** The status area. width: its clientWidth (a browser's layout width; none by default). */
export function fakeRoot(width) {
  const root = fakeDocument().createElement("div");
  if (width !== undefined) root.clientWidth = width;
  return root;
}

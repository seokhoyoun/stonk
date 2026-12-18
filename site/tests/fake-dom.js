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
  constructor(doc, tag) {
    super(doc);
    this.tagName = tag.toUpperCase();
    this.attributes = {};
    this.className = "";
  }
  setAttribute(name, value) {
    this.attributes[name] = String(value);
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
    createTextNode: (text) => new Text(doc, text),
  };
  return doc;
}

export function fakeRoot() {
  return fakeDocument().createElement("div");
}

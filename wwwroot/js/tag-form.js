/* The form of a tag (Pages/Tasks/Labels/Edit): the preview shows the tag as the lists will, with the name and the colour as they are typed and
   picked. The colour is a mark (data-colour, COLOR-10) that matui.js turns into the dot; MatUi.refresh draws it again after a change. */
(function () {
  'use strict';

  const preview = document.querySelector('[data-tag-preview]');
  const form = preview && preview.closest('form');
  const name = form && form.querySelector('[name="Name"]');
  const colour = form && form.querySelector('[name="Color"]');
  if (!preview || !name || !colour) return;

  function update() {
    preview.textContent = name.value.trim() || 'Tag';
    preview.setAttribute('data-colour', colour.value);
    if (window.MatUi) window.MatUi.refresh(preview.parentElement);
  }

  name.addEventListener('input', update);
  colour.addEventListener('input', update);
  colour.addEventListener('change', update);
})();

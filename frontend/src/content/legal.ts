/** Plain-data content for the /privacy and /terms pages. Rendered by components/Legal/LegalPage.tsx. */

export const LEGAL_UPDATED = "2026-12-01";
export const LEGAL_CONTACT_URL = "https://github.com/KeremVona/AgriTech/issues";
const REPOSITORY_URL = "https://github.com/KeremVona/AgriTech";

export interface LegalLink {
  label: string;
  href: string;
}

export interface LegalSection {
  id: string;
  heading: string;
  paragraphs?: string[];
  bullets?: string[];
  /** Optional closing paragraphs shown after the bullets. */
  after?: string[];
  /** Optional link shown as the last line of the section. */
  link?: LegalLink;
}

export interface LegalDocument {
  title: string;
  intro: string;
  sections: LegalSection[];
}

const CONTACT_LINK: LegalLink = {
  label: "Open an issue on GitHub",
  href: LEGAL_CONTACT_URL,
};

export const PRIVACY: LegalDocument = {
  title: "Privacy",
  intro:
    "AgriTech is a graduation project by three software engineering students. This page explains, in plain words, what happens to your data when you use the public demo.",
  sections: [
    {
      id: "who-we-are",
      heading: "Who we are",
      paragraphs: [
        "AgriTech is a non-commercial graduation and portfolio project by Kerem Can Baş, Abdulvahap Akdağ and Akif Şenyiğit, based in Türkiye.",
        "It is a demo. It is not a service for real farm decisions, and we do not sell anything.",
      ],
    },
    {
      id: "no-accounts",
      heading: "No accounts, no login",
      paragraphs: [
        "You do not sign up and you do not log in. We do not ask for your name, email address or phone number.",
        "The demo is public. Anyone who visits can use it and see the demo data in it.",
      ],
    },
    {
      id: "what-we-handle",
      heading: "What the demo handles",
      bullets: [
        "Leaf photos you upload on the diagnostics page.",
        "Parcels (field shapes) you draw on the map, and the demo data that goes with them, such as crop and simulated sensor readings.",
        "Simulated watering commands you start.",
        "Technical data that any web server sees, such as your IP address and browser type.",
      ],
      after: [
        "Please do not upload photos of people, or photos that show your real home or a private place. Draw demo shapes instead of your real land if you want to keep its location private.",
      ],
    },
    {
      id: "leaf-photos",
      heading: "Leaf photos",
      paragraphs: [
        "When you pick a photo, your browser sends it to our image-analysis service (the ML service). The service checks the file type and size, runs the model and returns a result.",
        "In the code, the service reads the photo in memory and does not write it to disk. The backend does not receive the photo from the website, and the website does not save it to our database. The service logs only technical details such as the predicted label, the confidence and how long the analysis took.",
        "The preview you see on screen is made in your own browser and is dropped when you replace or remove the photo.",
      ],
      // TODO(verify): confirm in the deployed ML service that no reverse proxy, uvicorn access log or volume keeps request bodies. Checked in code only: ml-service/main.py has no file writes.
    },
    {
      id: "ai-advice",
      heading: "AI advice (Google Gemini)",
      paragraphs: [
        "After a diagnosis, the website asks our backend for advice about the disease. If the backend does not already have saved advice for that disease, it asks Google Gemini to write it.",
        "We send Gemini only text about the disease: the crop name, the disease name, its scientific name, a severity label and an internal class key. We do not send your photo, your location, your parcels or your IP address.",
        "Google handles that request under its own terms. The advice we get back is saved in our database and reused for later visitors with the same diagnosis.",
      ],
    },
    {
      id: "map-and-parcels",
      heading: "Map and parcels",
      paragraphs: [
        "Parcels you draw, and the demo data attached to them, are stored in our PostgreSQL database so the map and the irrigation views can show them. They are not linked to a person, because there are no accounts.",
        "Because the demo is public, other visitors may see parcels that you draw until the data is reset.",
      ],
    },
    {
      id: "weather",
      heading: "Weather data",
      paragraphs: [
        "Weather forecasts come from Open-Meteo. Our backend fetches them, not your browser. It sends the approximate coordinates of a parcel (rounded to four decimals) and nothing about you.",
        "Open-Meteo therefore sees our server, not your device.",
      ],
    },
    {
      id: "third-parties",
      heading: "Services your browser contacts",
      paragraphs: [
        "Some things load straight from other companies. When that happens, they can see your IP address and browser details, as with any website.",
      ],
      bullets: [
        "Google Fonts, for the Inter and JetBrains Mono fonts. This happens when any page loads.",
        "Esri World Imagery, for the satellite map tiles.",
        "OpenStreetMap, for the street map tiles.",
      ],
      after: [
        "The map providers also receive the map area you are looking at, because that is how tiles are requested. Each provider has its own privacy policy. We do not control them.",
      ],
    },
    {
      id: "browser-storage",
      heading: "Cookies and browser storage",
      paragraphs: [
        "We do not set cookies. We do not use analytics, advertising or tracking scripts.",
        "The site uses your browser session storage for one small item: a flag that remembers that the landing page intro animation has already played, so it does not repeat. It stays only in that browser tab session. It does not identify you and is never used for tracking.",
      ],
    },
    {
      id: "logs",
      heading: "Server logs and rate limits",
      paragraphs: [
        "Our hosting and servers may record technical logs, including IP addresses, to keep the demo secure, fix errors and limit abuse. We are adding limits on how many requests one IP address can make.",
        "We do not use these logs to profile or identify visitors.",
      ],
      // TODO(verify): confirm which components (reverse proxy, hosting provider, backend) actually log IP addresses and how long logs are kept; add a retention period once known.
    },
    {
      id: "retention",
      heading: "How long data is kept",
      paragraphs: [
        "Demo data is reset regularly, currently every night. Parcels you draw and other demo records may be removed at that point, or earlier, without notice.",
        "Saved AI advice texts and the built-in demo content may be kept. They contain no personal data.",
      ],
      // TODO(verify): confirm the nightly reset job exists, what it clears (parcels, advice cache, logs) and what it keeps.
    },
    {
      id: "kvkk",
      heading: "KVKK and your rights",
      paragraphs: [
        "KVKK is the Turkish Personal Data Protection Law (Law No. 6698). We try to follow its principles: collect little, use data only for running the demo, keep it only as long as needed, and be open about it.",
        "We do not claim formal legal compliance. This is a student project, not a company with a data protection officer.",
        "Because we do not ask for your name or email, we usually cannot tell which data is yours. If you think something about you is in the demo, such as a photo or a drawn parcel, tell us and we will look at removing it.",
      ],
      link: CONTACT_LINK,
    },
    {
      id: "children",
      heading: "Children",
      paragraphs: [
        "The demo is not aimed at children, and we do not knowingly collect data from them.",
      ],
    },
    {
      id: "changes",
      heading: "Changes to this page",
      paragraphs: [
        "If we change how the demo handles data, we will update this page and the date at the top.",
      ],
    },
    {
      id: "contact",
      heading: "Contact",
      paragraphs: [
        "We have no email address for this project. Please contact us through GitHub issues.",
      ],
      link: CONTACT_LINK,
    },
  ],
};

export const TERMS: LegalDocument = {
  title: "Terms of use",
  intro:
    "These are the rules for using the AgriTech demo. They are short on purpose. By using the site, you agree to them.",
  sections: [
    {
      id: "what-this-is",
      heading: "What this site is",
      paragraphs: [
        "AgriTech is a public demo made by three students for their graduation project. It shows a field map, leaf disease diagnostics and simulated irrigation.",
        "It is for learning and showing our work. It is not a commercial product, and it comes with no promise that it will be available, accurate or free of errors.",
      ],
    },
    {
      id: "not-advice",
      heading: "Not professional advice",
      paragraphs: ["Please do not make real farm decisions from this demo."],
      bullets: [
        "Disease diagnoses are estimates from a machine learning model. The model can be wrong, especially with unusual photos or crops it does not know.",
        "Advice texts are written with the help of an AI model and a built-in knowledge base. They are not checked by an agronomist.",
        "Irrigation numbers come from simulations with demo data. They are not measurements from real sensors or valves.",
        "The images in the disease progression studio are AI-generated illustrations. They are not photos of real diseased plants.",
      ],
      after: [
        "For a real crop problem, ask a qualified agronomist or your local agricultural extension service.",
      ],
    },
    {
      id: "acceptable-use",
      heading: "Acceptable use",
      paragraphs: [
        "Please use the demo the way a visitor would. You agree not to:",
      ],
      bullets: [
        "attack, overload or try to break the site or the services behind it;",
        "scrape it or send automated or repeated requests that create load, and please respect the rate limits;",
        "upload other people’s personal data, or photos of people;",
        "upload illegal content, or anything you do not have the right to share;",
        "try to get around limits, or reach data and systems that are not meant to be public.",
      ],
      after: [
        "We may block traffic or remove content that breaks these rules.",
      ],
    },
    {
      id: "demo-data",
      heading: "Demo data can disappear",
      paragraphs: [
        "The demo is public and shared. Parcels, simulated watering and other data may be reset or deleted at any time, and they are reset regularly. Do not rely on anything you make here being kept.",
      ],
    },
    {
      id: "third-party",
      heading: "Third-party services",
      paragraphs: [
        "The demo uses services from others: Google Gemini for advice texts, Open-Meteo for weather, Esri and OpenStreetMap for map tiles, and Google Fonts. Their own terms apply when they are involved, and we are not responsible for them.",
        "Map data from OpenStreetMap is © OpenStreetMap contributors. See the Privacy page for what each service can see.",
      ],
    },
    {
      id: "open-source",
      heading: "Open-source code",
      paragraphs: [
        `The source code is public on GitHub (${REPOSITORY_URL}).`,
        "At the time of writing, the repository does not include a license file. Unless a license is added, all rights to the code stay with its authors, and these terms do not give you permission to copy, change or reuse it. If you want to reuse something, ask us first.",
      ],
      // TODO(verify): no LICENSE file was found in the repo root on 2026-12-01. Update this section if a license is added.
    },
    {
      id: "liability",
      heading: "No warranty, limited liability",
      paragraphs: [
        "The demo is provided “as is”, without any warranty. We do not promise that it is correct, safe for any purpose or always online.",
        "To the extent the law allows, we are not responsible for any loss or damage that comes from using the demo or from relying on what it shows, including crop loss, money or time. Some rights you have under Turkish consumer or other mandatory law cannot be removed by these terms, and nothing here tries to remove them.",
      ],
    },
    {
      id: "changes",
      heading: "Changes to these terms",
      paragraphs: [
        "We may change these terms or the demo at any time. The date at the top shows the latest update. If you keep using the demo after a change, you accept the new terms.",
      ],
    },
    {
      id: "contact",
      heading: "Contact",
      paragraphs: [
        "Questions, problems or removal requests? We have no email for this project, so please use GitHub issues.",
      ],
      link: CONTACT_LINK,
    },
  ],
};

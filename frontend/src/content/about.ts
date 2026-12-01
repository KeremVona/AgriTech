import { REPOSITORY_URL } from '../components/Landing/landingContent.ts';

/** Everything shown on /about. Edit the text here; the page layout lives in pages/AboutPage.tsx. */

export interface TeamLink {
  label: 'GitHub' | 'LinkedIn' | 'Website' | 'Email';
  href: string;
}

export interface TeamMember {
  name: string;
  role: string;
  summary: string;
  built: readonly string[];
  /** Only links that exist are shown. */
  links: readonly TeamLink[];
}

export const ABOUT_INTRO = {
  title: 'Three students, one field, a lot of questions.',
  body:
    'AgriTech is our graduation project at university. We wanted to see how far three software engineering students could take one idea: ' +
    'give a small farm the same tools a research lab has, in a browser.',
} as const;

// TODO(kerem): check the roles and the "built" lists, and add LinkedIn links.
export const TEAM: readonly TeamMember[] = [
  {
    name: 'Kerem Can Baş',
    role: 'Project lead · Frontend · Machine learning',
    summary: 'Designed the product and built everything you click, plus the plant disease model behind the leaf scan.',
    built: [
      'React and TypeScript frontend: field map, leaf diagnostics, disease progression studio, water dashboard',
      'Plant disease classifier: 7 crops, 33 classes, trained on about 250,000 photos',
      'Design system, landing page and blog',
    ],
    links: [{ label: 'GitHub', href: 'https://github.com/KeremVona' }],
  },
  {
    name: 'Abdulvahap Akdağ',
    role: '3D modelling · Machine learning',
    summary: 'Builds the 3D plant models behind the anatomy explorer and works on the machine learning side.',
    built: [
      '3D plant anatomy models for the Phase 4 explorer',
      'Machine learning work on the plant disease model',
    ],
    links: [{ label: 'GitHub', href: 'https://github.com/akdagVahap' }],
  },
  {
    name: 'Akif Şenyiğit',
    role: 'Backend · Data · IoT messaging',
    summary: 'Built the API, the spatial database and the irrigation engine that decides when the valve opens.',
    built: [
      'ASP.NET Core API with PostgreSQL and PostGIS for fields and parcels',
      'FAO-56 water balance and irrigation scheduling engine',
      'MQTT broker, soil sensor simulator and valve controller',
    ],
    links: [{ label: 'GitHub', href: 'https://github.com/syakif' }],
  },
];

export const STATS = [
  { value: '33', label: 'crop and disease classes' },
  { value: '~250k', label: 'training photos' },
  { value: '5', label: 'services working together' },
  { value: '6', label: 'project phases' },
] as const;

export const STACK = [
  { group: 'Frontend', items: ['React 19', 'TypeScript', 'Vite', 'Tailwind CSS', 'Leaflet', 'Recharts', 'WebGL'] },
  { group: 'Backend', items: ['.NET 10', 'ASP.NET Core', 'EF Core', 'PostgreSQL', 'PostGIS', 'MQTT (Mosquitto)'] },
  { group: 'Machine learning', items: ['PyTorch', 'DINOv2', 'ConvNeXt', 'FastAPI', 'Gemini (advice)'] },
  { group: 'Data and tools', items: ['Open-Meteo', 'FAO-56', 'Docker', 'GitHub'] },
] as const;

export interface ArchitectureNode {
  title: string;
  detail: string;
}

/** Read left to right: who talks to whom. */
export const ARCHITECTURE: readonly { column: string; nodes: readonly ArchitectureNode[] }[] = [
  { column: 'In the browser', nodes: [{ title: 'Web app', detail: 'React, TypeScript' }] },
  {
    column: 'Services',
    nodes: [
      { title: 'API', detail: 'ASP.NET Core' },
      { title: 'ML service', detail: 'FastAPI, PyTorch' },
    ],
  },
  {
    column: 'Data and devices',
    nodes: [
      { title: 'Database', detail: 'PostgreSQL + PostGIS' },
      { title: 'Message broker', detail: 'MQTT, sensors and valves' },
      { title: 'Outside services', detail: 'Gemini, Open-Meteo' },
    ],
  },
];

export type PhaseStatus = 'Done' | 'In review' | 'Planned';

// TODO(kerem): keep these statuses current.
export const TIMELINE: readonly { phase: string; title: string; status: PhaseStatus }[] = [
  { phase: 'Phase 1', title: 'Plant disease model and progression studio', status: 'Done' },
  { phase: 'Phase 2', title: 'Field map and spatial database', status: 'Done' },
  { phase: 'Phase 3', title: 'Sensors, weather and smart irrigation', status: 'In review' },
  { phase: 'Phase 4', title: '3D plant anatomy explorer', status: 'Planned' },
  { phase: 'Phase 5', title: 'Türkiye regional risk map', status: 'Planned' },
  { phase: 'Phase 6', title: 'Everything in one dashboard', status: 'Planned' },
];

export const ABOUT_LINKS = { repository: REPOSITORY_URL } as const;

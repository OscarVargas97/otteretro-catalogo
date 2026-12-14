-- #235: el .exe de cada juego lo resuelve la app en la carpeta instalada; el catálogo solo dice qué juegos hay detrás de cada id.
ALTER TABLE catalog.steam_app DROP COLUMN run;

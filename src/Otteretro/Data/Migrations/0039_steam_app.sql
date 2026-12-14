-- #231: qué juegos hay detrás de un ID de Steam, cuando no basta el `steam_app_id` de la versión: ediciones (varios ID para un juego)
-- y colecciones (un ID con varios juegos; `run` es el ejecutable de cada uno dentro de la carpeta instalada).
CREATE TABLE catalog.steam_app (
    app_id     INTEGER NOT NULL,
    version_id INTEGER NOT NULL,
    run        TEXT,
    PRIMARY KEY (app_id, version_id)
);

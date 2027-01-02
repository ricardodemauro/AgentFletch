CREATE TABLE af."HostEpoch" (
    "Id" integer NOT NULL,
    "Epoch" bigint NOT NULL,
    "Dirty" boolean NOT NULL,
    CONSTRAINT "PK_HostEpoch" PRIMARY KEY ("Id"),
    CONSTRAINT "CK_Epoch" CHECK ("Id" = 1 AND "Epoch" >= 0)
);


INSERT INTO af."HostEpoch" ("Id", "Dirty", "Epoch")
VALUES (1, FALSE, 0);

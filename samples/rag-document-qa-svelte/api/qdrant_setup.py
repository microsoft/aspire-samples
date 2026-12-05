"""Qdrant client initialization and collection management."""

import logging
import os

from qdrant_client import AsyncQdrantClient
from qdrant_client.http.models import Distance, VectorParams

# Versioned: bump the suffix whenever the stored payload changes, so the API never reads points that an older
# version of the sample wrote (for example to a persisted Qdrant volume). Re-index after upgrading.
COLLECTION_NAME = "documents_v2"
# One payload-only entry per document (title, chunk count, active version). Questions and the document list use
# only the chunks of each document's active version, so overwriting this entry is what switches an upload live.
CATALOG_COLLECTION_NAME = f"{COLLECTION_NAME}_catalog"
# Matches text-embedding-3-small (the default embeddings model).
EMBEDDING_DIMENSION = int(os.getenv("EMBEDDING_DIMENSION", "1536"))

logger = logging.getLogger("document_qa.qdrant")


def create_qdrant_client() -> AsyncQdrantClient:
    """Create a client from the `qdrant` reference Aspire injects (QDRANT_HTTPURI, QDRANT_APIKEY)."""
    return AsyncQdrantClient(
        url=os.environ.get("QDRANT_HTTPURI"),
        api_key=os.environ.get("QDRANT_APIKEY"),
        # The dev Qdrant container serves plain HTTP; don't warn about the API key on http://.
        https=os.environ.get("QDRANT_HTTPURI", "").startswith("https"),
    )


async def ensure_collections(client: AsyncQdrantClient) -> None:
    """Create the chunk collection (cosine distance) and the document catalog if they don't exist yet."""
    if not await client.collection_exists(COLLECTION_NAME):
        await client.create_collection(
            collection_name=COLLECTION_NAME,
            vectors_config=VectorParams(size=EMBEDDING_DIMENSION, distance=Distance.COSINE),
        )
        logger.info("Created Qdrant collection %s", COLLECTION_NAME,
                    extra={"db.collection.name": COLLECTION_NAME, "rag.embedding.dimensions": EMBEDDING_DIMENSION})
    if not await client.collection_exists(CATALOG_COLLECTION_NAME):
        # No vectors: catalog entries are read by listing them, never by similarity search.
        await client.create_collection(collection_name=CATALOG_COLLECTION_NAME, vectors_config={})
        logger.info("Created Qdrant collection %s", CATALOG_COLLECTION_NAME,
                    extra={"db.collection.name": CATALOG_COLLECTION_NAME})

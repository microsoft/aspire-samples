import logging
import os
import re
from collections.abc import Mapping
from http import HTTPStatus
from typing import Annotated, Optional

from telemetry import configure_opentelemetry, instrument_app

# Configure providers before anything creates loggers or the app.
configure_opentelemetry()

from fastapi import Depends, FastAPI, Header, Path, Query, Request, Response, status
from fastapi.exceptions import RequestValidationError
from fastapi.openapi.utils import get_openapi
from fastapi.responses import HTMLResponse, JSONResponse
from scalar_fastapi import Layout, get_scalar_api_reference
from starlette.exceptions import HTTPException

from board import BoardConflict, TaskNotFound, board, seed_sample_tasks, simulate_traffic
from models import (
    MAX_ASSIGNEE_LENGTH,
    MAX_TASKS,
    BoardSummary,
    DemoResult,
    HealthStatus,
    Priority,
    Status,
    Task,
    TaskCreate,
    TaskUpdate,
    ValidationProblemDetails,
    problem_response,
)

logger = logging.getLogger("contoso.taskboard")

# Demo-only endpoints (seed, simulate) are enabled by the AppHost in run mode.
DEMO_ENDPOINTS = os.getenv("ENABLE_DEMO_ENDPOINTS", "").strip().lower() in {"1", "true", "yes", "on"}

# A fixed Scalar release, so the API reference page doesn't change underneath the sample.
SCALAR_JS_URL = "https://cdn.jsdelivr.net/npm/@scalar/api-reference@1.86.1"

app = FastAPI(
    title="Contoso Task Board API",
    summary="A lightweight task board for a platform engineering team.",
    description=(
        "Create, triage, assign, and move tasks across the **To do → In progress → Blocked → Done** "
        "columns. Served by FastAPI behind YARP at `/api`, orchestrated and observed with **Aspire**.\n\n"
        "Errors use [RFC 9457 problem details](https://www.rfc-editor.org/rfc/rfc9457) "
        "(`application/problem+json`). Data is kept in memory: it resets, and task ids start again at 1, "
        "when the API restarts. Task reads return a `Board-Generation` header that changes with every restart; "
        "send it back on `PATCH` and `DELETE` so an id from before a restart gets `412 Precondition Failed` "
        "instead of changing a different task."
    ),
    version="2.0.0",
    openapi_tags=[
        {"name": "Tasks", "description": "Create, update, move, and delete tasks."},
        {"name": "Board", "description": "Board-wide views."},
        {"name": "System", "description": "Service health."},
        {"name": "Demo", "description": "Local development helpers (enabled by the AppHost in run mode)."},
    ],
)
instrument_app(app)

# YARP serves this API under /api and says so with `X-Forwarded-Prefix: /api` (see apphost.mts).
FORWARDED_PREFIX = re.compile(r"(/[A-Za-z0-9._~-]+)+")


@app.middleware("http")
async def apply_forwarded_prefix(request: Request, call_next):
    """Use the proxy's path prefix as the ASGI root_path. FastAPI then lists it under `servers` in the
    OpenAPI document, and Scalar loads the schema and sends requests through the proxy."""
    prefix = request.headers.get("x-forwarded-prefix", "").rstrip("/")
    if FORWARDED_PREFIX.fullmatch(prefix):
        request.scope["root_path"] = prefix
    return await call_next(request)


NOT_FOUND = {
    404: problem_response(
        "No task exists with the given id.",
        example={
            "type": "about:blank",
            "title": "Not Found",
            "status": 404,
            "detail": "Task 42 was not found.",
            "instance": "/tasks/42",
        },
    )
}
BOARD_FULL = {
    409: problem_response(
        "The board is full.",
        example={
            "type": "about:blank",
            "title": "Conflict",
            "status": 409,
            "detail": f"The board already holds the maximum of {MAX_TASKS} tasks.",
            "instance": "/tasks",
        },
    )
}
BLOCKED_TO_DONE = {
    409: problem_response(
        "The status change isn't allowed from the task's current column.",
        example={
            "type": "about:blank",
            "title": "Conflict",
            "status": 409,
            "detail": "Task 5 is blocked; move it to in_progress before marking it done.",
            "instance": "/tasks/5",
        },
    )
}
INVALID = {422: problem_response("The request failed validation.", ValidationProblemDetails)}

# Task ids start again at 1 when the API restarts, so a client holding ids from an earlier process
# could change a different task that reuses one. Reads say which process's ids they return, and
# changes can say which ids they mean.
GENERATION_HEADER = "Board-Generation"
GENERATION_EXAMPLE = "3f9c2a7be41d8065"
WITH_GENERATION = {
    200: {
        "headers": {
            GENERATION_HEADER: {
                "description": "Identifies this API process's task ids; it changes when the API restarts. "
                f"Send it back as `{GENERATION_HEADER}` on `PATCH` and `DELETE`.",
                "schema": {"type": "string", "example": GENERATION_EXAMPLE},
            }
        }
    }
}
STALE_GENERATION = {
    412: problem_response(
        f"The `{GENERATION_HEADER}` header is from before an API restart, so the id may now belong to a "
        "different task. Nothing changed; reload the board.",
        example={
            "type": "about:blank",
            "title": "Precondition Failed",
            "status": 412,
            "detail": "The API restarted after you loaded the board, so task 7 may be a different task now. "
            "Reload the board and try again.",
            "instance": "/tasks/7",
        },
    )
}


# --- Problem details ---------------------------------------------------------

def _problem(
    request: Request, status_code: int, detail: Optional[str], headers: Optional[Mapping[str, str]] = None, **extra
) -> JSONResponse:
    body = {
        "type": "about:blank",
        "title": HTTPStatus(status_code).phrase,
        "status": status_code,
        "detail": detail,
        "instance": request.url.path,
        **extra,
    }
    return JSONResponse(body, status_code=status_code, headers=headers, media_type="application/problem+json")


@app.exception_handler(TaskNotFound)
async def not_found_handler(request: Request, exc: TaskNotFound):
    return _problem(request, 404, str(exc))


@app.exception_handler(BoardConflict)
async def conflict_handler(request: Request, exc: BoardConflict):
    return _problem(request, 409, str(exc))


# Starlette's HTTPException (FastAPI's is a subclass) also covers routing errors: unknown URLs and 405s.
@app.exception_handler(HTTPException)
async def http_exception_handler(request: Request, exc: HTTPException):
    return _problem(request, exc.status_code, str(exc.detail), headers=exc.headers)


@app.exception_handler(RequestValidationError)
async def validation_handler(request: Request, exc: RequestValidationError):
    errors: dict[str, list[str]] = {}
    for error in exc.errors():
        errors.setdefault(".".join(str(p) for p in error["loc"]), []).append(error["msg"])
    return _problem(request, 422, "One or more validation errors occurred.", errors=errors)


# --- System ------------------------------------------------------------------

@app.get("/", include_in_schema=False)
def read_root(request: Request):
    prefix = request.scope.get("root_path", "")
    return {
        "service": app.title,
        "version": app.version,
        "documentation": {"scalar": f"{prefix}/scalar", "openapi": f"{prefix}{app.openapi_url}"},
    }


@app.get("/scalar", include_in_schema=False)
def scalar_reference(request: Request):
    reference = get_scalar_api_reference(
        openapi_url=request.scope.get("root_path", "") + app.openapi_url,
        title="Contoso Task Board API reference",
        scalar_js_url=SCALAR_JS_URL,
        layout=Layout.MODERN,
        default_open_all_tags=True,
        telemetry=False,
    )
    # scalar-fastapi emits a bare <html> tag; add a language for accessibility.
    return HTMLResponse(reference.body.decode("utf-8").replace("<html>", '<html lang="en">', 1))


@app.get(
    "/health",
    tags=["System"],
    summary="Health check",
    description="Returns 200 while the API is serving requests. Used by the Aspire health check.",
    response_model=HealthStatus,
)
def health_check():
    return HealthStatus(status="healthy")


# --- Tasks -------------------------------------------------------------------

TaskId = Annotated[int, Path(ge=1, description="Task id.", examples=[7])]


def require_current_generation(
    task_id: TaskId,
    generation: Annotated[
        Optional[str],
        Header(
            alias=GENERATION_HEADER,
            description=f"The `{GENERATION_HEADER}` response header from the read that listed this task. "
            "If the API has restarted since, the request fails with `412` and changes nothing. "
            "Optional: without it the change isn't checked. The app always sends it.",
        ),
    ] = None,
) -> None:
    if generation and generation != board.generation:
        raise HTTPException(
            status.HTTP_412_PRECONDITION_FAILED,
            f"The API restarted after you loaded the board, so task {task_id} may be a different task now. "
            "Reload the board and try again.",
            headers={GENERATION_HEADER: board.generation},
        )


@app.get(
    "/tasks",
    tags=["Tasks"],
    summary="List tasks",
    description="Returns tasks in creation order. Filter by `status`, `priority`, and/or `assignee` "
    "(case-insensitive exact match) and page with `skip`/`limit`.",
    response_model=list[Task],
    responses={**WITH_GENERATION, **INVALID},
)
def list_tasks(
    response: Response,
    status_filter: Annotated[Optional[Status], Query(alias="status", description="Only tasks in this column.")] = None,
    priority: Annotated[Optional[Priority], Query(description="Only tasks with this priority.")] = None,
    assignee: Annotated[
        Optional[str],
        Query(max_length=MAX_ASSIGNEE_LENGTH, description="Only tasks owned by this person.", examples=["Priya Patel"]),
    ] = None,
    skip: Annotated[int, Query(ge=0, description="Tasks to skip.")] = 0,
    limit: Annotated[int, Query(ge=1, le=MAX_TASKS, description="Page size.")] = MAX_TASKS,
):
    response.headers[GENERATION_HEADER] = board.generation
    return board.list(status_filter, priority, assignee, skip, limit)


@app.get(
    "/tasks/{task_id}",
    tags=["Tasks"],
    summary="Get a task",
    description="Returns a single task by id.",
    response_model=Task,
    responses={**WITH_GENERATION, **NOT_FOUND, **INVALID},
)
def get_task(task_id: TaskId, response: Response):
    response.headers[GENERATION_HEADER] = board.generation
    return board.get(task_id)


@app.post(
    "/tasks",
    tags=["Tasks"],
    summary="Create a task",
    description=f"Adds a task to the board. The board holds at most {MAX_TASKS} tasks; "
    "creating one more returns `409 Conflict`.",
    response_model=Task,
    status_code=status.HTTP_201_CREATED,
    responses={**BOARD_FULL, **INVALID},
)
def create_task(task: TaskCreate):
    return board.create(task)


@app.patch(
    "/tasks/{task_id}",
    tags=["Tasks"],
    summary="Update or move a task",
    description="Partially updates a task: only the supplied fields change. Changing `status` moves the task "
    "to another column and is recorded as a `taskboard.transition` span. Blocked tasks can't jump straight "
    f"to `done` (`409 Conflict`). Send `{GENERATION_HEADER}` so an id from before an API restart gets `412` "
    "instead of changing a different task.",
    response_model=Task,
    responses={**NOT_FOUND, **BLOCKED_TO_DONE, **STALE_GENERATION, **INVALID},
    dependencies=[Depends(require_current_generation)],
)
def update_task(task_id: TaskId, changes: TaskUpdate):
    return board.update(task_id, changes)


@app.delete(
    "/tasks/{task_id}",
    tags=["Tasks"],
    summary="Delete a task",
    description=f"Permanently removes a task from the board. Send `{GENERATION_HEADER}` so an id from before "
    "an API restart gets `412` instead of deleting a different task.",
    status_code=status.HTTP_204_NO_CONTENT,
    responses={**NOT_FOUND, **STALE_GENERATION, **INVALID},
    dependencies=[Depends(require_current_generation)],
)
def delete_task(task_id: TaskId):
    board.delete(task_id)


@app.get(
    "/board/summary",
    tags=["Board"],
    summary="Board summary",
    description="Task counts per column plus the number of overdue and urgent open tasks.",
    response_model=BoardSummary,
)
def board_summary():
    return board.summary()


if DEMO_ENDPOINTS:

    @app.post(
        "/demo/seed",
        tags=["Demo"],
        summary="Seed sample data",
        description="Replaces the board with a dozen realistic platform-team tasks. "
        "Invoked by the **Seed sample data** command in the Aspire dashboard.",
        response_model=DemoResult,
    )
    def seed():
        return seed_sample_tasks()

    @app.post(
        "/demo/simulate",
        tags=["Demo"],
        summary="Simulate traffic",
        description="Runs rounds of team activity (new tasks, pick-ups, blocks, completions, and one rejected "
        "blocked → done move) so traces, metrics, and logs populate. To keep the board tidy it deletes the "
        "oldest finished tasks that it created itself, never any others. "
        "Invoked by the **Simulate traffic** command.",
        response_model=DemoResult,
        responses=INVALID,
    )
    def simulate(rounds: Annotated[int, Query(ge=1, le=20, description="Rounds of activity.")] = 6):
        return simulate_traffic(rounds)


def custom_openapi():
    """Advertise error responses as application/problem+json."""
    if not app.openapi_schema:
        schema = get_openapi(
            title=app.title,
            version=app.version,
            summary=app.summary,
            description=app.description,
            routes=app.routes,
            tags=app.openapi_tags,
        )
        for path in schema["paths"].values():
            for operation in path.values():
                for code, response in operation.get("responses", {}).items():
                    content = response.get("content", {})
                    if code.startswith(("4", "5")) and "application/json" in content:
                        content["application/problem+json"] = content.pop("application/json")
        app.openapi_schema = schema
    return app.openapi_schema


app.openapi = custom_openapi

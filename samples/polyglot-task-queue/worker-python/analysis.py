"""Dataset analysis: the Python worker's job.

pandas profiles a CSV dataset (for example monthly sales by region): totals and averages for the
numeric columns, the leading group for the last numeric column (the measure) and its trend from
the earliest period to the latest.
"""

import json
import re
from io import StringIO

import pandas as pd

PERIOD_COLUMNS = {"month", "period", "date", "quarter", "week", "year"}
MAX_COLUMNS = 50
TOP_GROUPS = 10
CONTROL_CHARACTERS = re.compile(r"[\x00-\x1f\x7f-\x9f]")


class DatasetError(ValueError):
    """The document can't be analyzed: it isn't CSV, has no rows, has too many columns or labels
    with line breaks or other control characters, has no numeric columns, or its numbers aren't
    finite."""


def compact(value: float) -> str:
    """1284500 -> '1.28M', 18420 -> '18.4K'."""
    for divisor, suffix in ((1_000_000_000, "B"), (1_000_000, "M"), (1_000, "K")):
        if abs(value) >= divisor:
            return f"{value / divisor:.3g}{suffix}"
    return f"{value:,.0f}" if float(value).is_integer() else f"{value:,.2f}"


def load(csv_text: str) -> pd.DataFrame:
    try:
        frame = pd.read_csv(StringIO(csv_text), skipinitialspace=True)
    except (pd.errors.ParserError, pd.errors.EmptyDataError) as exc:
        raise DatasetError(f"The document is not a readable CSV dataset: {exc}") from exc
    if frame.empty:
        raise DatasetError("The dataset has a header but no rows.")
    if len(frame.columns) > MAX_COLUMNS:
        raise DatasetError(f"The dataset has {len(frame.columns)} columns; the analysis handles up to {MAX_COLUMNS}.")
    # Column names and text values end up in results and log messages, so keep them on one line.
    labels = [*map(str, frame.columns), *map(str, frame.select_dtypes(exclude="number").to_numpy().ravel())]
    if any(CONTROL_CHARACTERS.search(label) for label in labels):
        raise DatasetError("Column names and text values must not contain line breaks or other control characters.")
    return frame


def chronological(periods: pd.Index) -> pd.Index:
    """Puts period labels in time order: numbers (years, weeks) and labels pandas reads as dates
    (2026-07, Jul 2026, July, 2026-Q3). Other labels keep the order they appear in the dataset."""
    if pd.api.types.is_numeric_dtype(periods):
        return periods.sort_values()
    dates = pd.to_datetime(periods.astype(str), format="mixed", errors="coerce", utc=True)
    return periods[dates.argsort()] if dates.notna().all() else periods


def analyze(frame: pd.DataFrame) -> dict:
    """Returns the result envelope every worker sends back: headline, facts and details."""
    # Time columns label the rows, even when pandas reads them as numbers (a year or a week).
    periods = [column for column in frame.columns if str(column).strip().lower() in PERIOD_COLUMNS]
    period = periods[0] if periods else None
    # Empty columns have nothing to profile (pandas reads them as all-NaN numbers).
    values = frame.drop(columns=periods).dropna(axis="columns", how="all")
    numeric = values.select_dtypes(include="number")
    if numeric.empty:
        columns = ", ".join(map(str, frame.columns))
        raise DatasetError(f"The dataset has no numeric columns to analyze (found: {columns}).")

    measure = str(numeric.columns[-1])
    group = next((str(column) for column in values.columns if column not in numeric.columns), None)
    total = float(numeric[measure].sum())

    details: dict = {
        "rows": len(frame),
        "columns": [str(column) for column in frame.columns],
        "measure": measure,
        "numeric": {
            str(column): {
                "sum": round(float(numeric[column].sum()), 2),
                "mean": round(float(numeric[column].mean()), 2),
                "min": round(float(numeric[column].min()), 2),
                "max": round(float(numeric[column].max()), 2),
            }
            for column in numeric.columns
        },
    }
    headline = f"{measure.capitalize()} totals {compact(total)}"
    facts = [
        {"label": "Rows", "value": f"{len(frame):,}"},
        {"label": f"Total {measure}", "value": compact(total)},
    ]

    if group:
        by_group = frame.groupby(group)[measure].sum().sort_values(ascending=False)
        leader, leader_total = str(by_group.index[0]), float(by_group.iloc[0])
        share = leader_total / total if total else 0
        details["groups"] = [{group: str(key), measure: round(float(value), 2)} for key, value in by_group.head(TOP_GROUPS).items()]
        headline += f" across {len(by_group)} {group}s; {leader} leads with {share:.0%}"
        facts.append({"label": f"Top {group}", "value": f"{leader} ({share:.0%})"})

    if period is not None:
        by_period = frame.groupby(period, sort=False)[measure].sum()
        by_period = by_period.reindex(chronological(by_period.index))
        if len(by_period) > 1 and by_period.iloc[0]:
            change = float(by_period.iloc[-1] / by_period.iloc[0] - 1)
            direction = "up" if change >= 0 else "down"
            details["trend"] = {"from": str(by_period.index[0]), "to": str(by_period.index[-1]), "change": round(change, 4)}
            headline += f", {direction} {abs(change):.0%} from {by_period.index[0]} to {by_period.index[-1]}"
            facts.append({"label": "Trend", "value": f"{change:+.1%}"})

    result = {"headline": headline, "facts": facts, "details": details}
    # Results travel as JSON, which has no NaN or Infinity: an `inf` cell or a total too large for a
    # float makes the dataset unprocessable rather than producing a message the API can't parse.
    try:
        json.dumps(result, allow_nan=False)
    except ValueError as exc:
        raise DatasetError("The dataset has infinite values or numbers too large to total.") from exc
    return result

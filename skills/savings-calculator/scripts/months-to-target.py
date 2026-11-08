#!/usr/bin/env python3
"""Deterministic "how many months to reach the target" calculator for the savings-calculator skill.

Positional args (all strings, per the file-skill run_skill_script contract):
    current_amount         e.g. "1000"
    monthly_contribution   e.g. "200"
    annual_rate_pct        e.g. "5" for 5%; use "0" if no growth rate is assumed
    target_amount          e.g. "50000"

Prints the number of whole months of monthly contributions needed for the balance to reach the target, and the
balance at that point. Same convention as project-savings.py: each contribution lands at the START of its month,
then the whole balance earns one month of interest (annual_rate_pct / 100 / 12). If the target is already met, the
answer is 0 months. If it can never be reached within 100 years, an error is printed instead of a number.
"""
import sys

MAX_MONTHS = 1200  # 100 years


def months_to_target(current_amount: float, monthly_contribution: float, annual_rate_pct: float, target_amount: float):
    monthly_rate = (annual_rate_pct / 100.0) / 12.0
    balance = current_amount
    months = 0

    while balance < target_amount:
        if months >= MAX_MONTHS:
            return None
        balance = (balance + monthly_contribution) * (1 + monthly_rate)
        months += 1

    return months, balance


def main() -> None:
    if len(sys.argv) != 5:
        print(
            "Error: expected exactly 4 arguments (current_amount monthly_contribution "
            "annual_rate_pct target_amount), got " + str(len(sys.argv) - 1)
        )
        sys.exit(1)

    try:
        current_amount = float(sys.argv[1])
        monthly_contribution = float(sys.argv[2])
        annual_rate_pct = float(sys.argv[3])
        target_amount = float(sys.argv[4])
    except ValueError as ex:
        print(f"Error: could not parse arguments as numbers: {ex}")
        sys.exit(1)

    if monthly_contribution < 0 or annual_rate_pct < 0:
        print("Error: monthly_contribution and annual_rate_pct must be zero or positive.")
        sys.exit(1)

    result = months_to_target(current_amount, monthly_contribution, annual_rate_pct, target_amount)
    if result is None:
        print("Error: the target is not reached within 100 years (1200 months) at this contribution and rate. "
              "The monthly contribution needs to increase.")
        sys.exit(1)

    months, balance = result
    print(f"Months needed to reach {target_amount:.2f}: {months} (balance then: {balance:.2f})")


if __name__ == "__main__":
    main()

using System;
using System.Collections.Generic;
using Model.Ops;
using Model.Ops.AutoDestinations;
using Model.Ops.Definition;
using RollingStock;
using Track;
using UnityEngine;

namespace GeneralWaybilling
{
    /// <summary>
    /// Industry component representing a repair/service station supply loader
    /// (such as a coal tower, diesel fuel stand, or repair parts track) as an outbound loading destination.
    /// Allows empty freight cars to be waybilled to the station to load supplies from station storage.
    /// </summary>
    public sealed class FuelingStandLoader : IndustryComponent
    {
        private readonly Load targetLoad;
        private readonly CarLoadTargetLoader? fuelingStand;
        private readonly Func<float, float> maxQuantityForDeltaTime;
        private readonly List<IOpsCar> matchingCarsBuffer = new List<IOpsCar>();
        private readonly Comparison<IOpsCar> compareByLoadDescending;

        public Load TargetLoad => targetLoad;

        public CarLoadTargetLoader? FuelingStand => fuelingStand;

        /// <summary>
        /// Initializes a fueling stand loading component bound to a repair station, load type,
        /// physical CarLoadTargetLoader spout, and tight spotting span.
        /// </summary>
        public FuelingStandLoader(
            Industry industry,
            Load load,
            CarLoadTargetLoader fuelingStand,
            string subId,
            string displayName,
            TrackSpan spottingSpan)
            : this(
                industry,
                load,
                subId,
                displayName,
                new TrackSpan[] { spottingSpan ?? throw new ArgumentNullException(nameof(spottingSpan)) },
                dt => (fuelingStand != null && fuelingStand.outputRate > 0f) ? fuelingStand.outputRate * dt : 0f)
        {
            if (fuelingStand == null)
            {
                throw new ArgumentNullException(nameof(fuelingStand));
            }

            this.fuelingStand = fuelingStand;
        }

        /// <summary>
        /// Initializes a supply loading component bound to a repair station's existing <see cref="IndustryUnloader"/>
        /// (such as repair parts), reusing its track spans and daily transfer rate.
        /// </summary>
        public FuelingStandLoader(
            Industry industry,
            Load load,
            IndustryUnloader sourceUnloader,
            string subId,
            string displayName,
            TrackSpan[] spottingSpans)
            : this(
                industry,
                load,
                subId,
                displayName,
                spottingSpans,
                dt => (sourceUnloader != null && sourceUnloader.carUnloadRate > 0f)
                    ? RateToValue(sourceUnloader.carUnloadRate, dt)
                    : 0f)
        {
            if (sourceUnloader == null)
            {
                throw new ArgumentNullException(nameof(sourceUnloader));
            }
        }

        private FuelingStandLoader(
            Industry industry,
            Load load,
            string subId,
            string displayName,
            TrackSpan[] spottingSpans,
            Func<float, float> maxQuantityForDeltaTime)
        {
            if (industry is null)
            {
                throw new ArgumentNullException(nameof(industry));
            }
            if (load is null)
            {
                throw new ArgumentNullException(nameof(load));
            }
            if (string.IsNullOrEmpty(subId))
            {
                throw new ArgumentNullException(nameof(subId));
            }
            if (spottingSpans is null || spottingSpans.Length == 0)
            {
                throw new ArgumentException("At least one spotting span is required.", nameof(spottingSpans));
            }

            Industry = industry;
            targetLoad = load;
            this.maxQuantityForDeltaTime = maxQuantityForDeltaTime ?? throw new ArgumentNullException(nameof(maxQuantityForDeltaTime));

            subIdentifier = subId;
            name = displayName;
            trackSpans = spottingSpans;
            carTypeFilter = load.carTypeFilter;
            sharedStorage = true;

            IsProgressionEnabled = industry.IsProgressionEnabled;
            IsTrackReachable = industry.IsTrackReachable;
            IsAnySpanReachable = industry.IsTrackReachable;

            compareByLoadDescending = CompareByLoadDescending;
        }

        /// <summary>
        /// Accepts cars carrying this stand's load so partially filled cars remain valid across save/load.
        /// </summary>
        public override bool AcceptsCarsWithLoad(Load checkLoad)
        {
            return checkLoad?.id == targetLoad.id;
        }

        /// <summary>
        /// Reports that this component draws from station storage for <paramref name="drawLoad"/>.
        /// </summary>
        public override bool FillsCarsFrom(Load drawLoad)
        {
            return drawLoad?.id == targetLoad.id;
        }

        /// <summary>
        /// Exposes this fueling stand as a When Empty -> From stock destination for compatible freight cars.
        /// </summary>
        public override IEnumerable<AutoDestinationOption> EnumerateAutoDestinations(AutoDestinationType destinationType, IOpsCar car)
        {
            if (destinationType != AutoDestinationType.Empty)
            {
                yield break;
            }

            if (targetLoad.carTypeFilter.Matches(car.CarType))
            {
                yield return new AutoDestinationOption(this, targetLoad.id, AutoDestinationTerms.Stock, targetLoad);
            }
        }

        /// <summary>
        /// Loads compatible cars spotted on the component's spans from station storage at its configured rate,
        /// clearing or cycling the waybill once each car is full.
        /// </summary>
        public override void Service(IIndustryContext ctx)
        {
            float available = ctx.AvailableToDraw(targetLoad);
            float remainingRate = maxQuantityForDeltaTime(ctx.DeltaTime);
            if (available <= 0f || remainingRate <= 0f)
            {
                return;
            }

            CollectMatchingCars(ctx);
            if (matchingCarsBuffer.Count == 0)
            {
                return;
            }

            foreach (IOpsCar car in matchingCarsBuffer)
            {
                if (!car.IsFull(targetLoad))
                {
                    float quantityToLoad = Mathf.Min(available, remainingRate);
                    if (quantityToLoad <= 0f)
                    {
                        break;
                    }

                    float loaded = car.Load(targetLoad, quantityToLoad, Identifier);
                    if (loaded > 0f)
                    {
                        ctx.RemoveFromStorage(targetLoad, loaded);
                        available -= loaded;
                        remainingRate -= loaded;
                    }
                }

                if (car.IsFull(targetLoad))
                {
                    car.SetWaybill(null, this, "Full");
                }
            }
        }

        /// <summary>
        /// Populates <see cref="matchingCarsBuffer"/> with compatible waybilled cars at the spout,
        /// ordered from most-loaded to least-loaded so nearly full cars finish first.
        /// </summary>
        private void CollectMatchingCars(IIndustryContext ctx)
        {
            matchingCarsBuffer.Clear();
            foreach (IOpsCar car in EnumerateCars(ctx, CarFilter.CarTypeMatches | CarFilter.WaybilledHere))
            {
                if (car.IsEmptyOrContains(targetLoad))
                {
                    matchingCarsBuffer.Add(car);
                }
            }

            if (matchingCarsBuffer.Count > 1)
            {
                matchingCarsBuffer.Sort(compareByLoadDescending);
            }
        }

        /// <summary>
        /// Compares two cars in descending order of their current quantity of <see cref="targetLoad"/>.
        /// </summary>
        private int CompareByLoadDescending(IOpsCar a, IOpsCar b)
        {
            return b.QuantityOfLoad(targetLoad).quantity.CompareTo(a.QuantityOfLoad(targetLoad).quantity);
        }

        /// <summary>
        /// No-op; fueling stands do not automatically generate inbound car orders.
        /// </summary>
        public override void OrderCars(IIndustryContext ctx)
        {
            // Fueling stands do not automatically generate car orders.
        }
    }
}

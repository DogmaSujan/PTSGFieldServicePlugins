using System;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace TimesheetPlugin
{
    public class CalculateTotalHours : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            // Get the execution context
            IPluginExecutionContext context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            IOrganizationServiceFactory serviceFactory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            IOrganizationService service = serviceFactory.CreateOrganizationService(context.UserId);
            ITracingService tracingService = (ITracingService)serviceProvider.GetService(typeof(ITracingService));

            try
            {
                // Verify this is the correct message and entity
                if (context.MessageName != "Update" || context.PrimaryEntityName != "dogma_timesheet")
                {
                    return;
                }

                // Check if the dogma_timeoffsite field is being updated
                if (!context.InputParameters.Contains("Target") || !(context.InputParameters["Target"] is Entity))
                {
                    return;
                }

                Entity targetEntity = (Entity)context.InputParameters["Target"];

                // Only proceed if dogma_timeoffsite is in the target entity (being updated)
                if (!targetEntity.Contains("dogma_timeoffsite"))
                {
                    return;
                }

                tracingService.Trace("Starting Total Hours Calculation");

                // Get the complete record to ensure we have all the time fields (removed dogma_arriveback)
                Entity timesheetRecord;
                try
                {
                    timesheetRecord = service.Retrieve("dogma_timesheet", targetEntity.Id,
                        new ColumnSet("dogma_timeoffsite", "dogma_timeonsite", "dogma_travel", "dogma_totalhours"));
                    tracingService.Trace("Successfully retrieved timesheet record");
                }
                catch (Exception ex)
                {
                    tracingService.Trace($"Error retrieving timesheet record: {ex.Message}");
                    throw;
                }

                // Update the timesheet record with values from the target entity
                // This ensures we're working with the latest values being updated
                foreach (var attribute in targetEntity.Attributes)
                {
                    timesheetRecord[attribute.Key] = attribute.Value;
                    tracingService.Trace($"Updated field {attribute.Key} with value: {attribute.Value}");
                }

                // Calculate total hours
                decimal totalHours;
                try
                {
                    totalHours = ComputeTotalHours(timesheetRecord, tracingService);
                    tracingService.Trace($"Total hours calculated: {totalHours}");
                }
                catch (Exception ex)
                {
                    tracingService.Trace($"Error calculating total hours: {ex.Message}");
                    throw;
                }

                // Only update if the calculated total is different from the current value
                string currentTotalText = "";
                decimal currentTotalValue = 0;
                try
                {
                    if (timesheetRecord.Contains("dogma_totalhours") && timesheetRecord["dogma_totalhours"] != null)
                    {
                        currentTotalText = timesheetRecord.GetAttributeValue<string>("dogma_totalhours");
                        if (!string.IsNullOrEmpty(currentTotalText))
                        {
                            decimal.TryParse(currentTotalText, out currentTotalValue);
                        }
                    }
                    tracingService.Trace($"Current total hours text: '{currentTotalText}', parsed as: {currentTotalValue}");
                }
                catch (Exception ex)
                {
                    tracingService.Trace($"Error getting current total hours: {ex.Message}");
                    // Continue with currentTotalValue = 0
                }

                if (Math.Abs(totalHours - currentTotalValue) > 0.01m) // Using small tolerance for comparison
                {
                    // Convert calculated hours to string format
                    string totalHoursText = totalHours.ToString("0.00");

                    // Update the dogma_totalhours field as text
                    Entity updateEntity = new Entity("dogma_timesheet")
                    {
                        Id = targetEntity.Id
                    };
                    updateEntity["dogma_totalhours"] = totalHoursText;

                    tracingService.Trace($"Updating total hours to text: '{totalHoursText}'");
                    service.Update(updateEntity);
                    tracingService.Trace($"Total hours updated successfully");
                }
                else
                {
                    tracingService.Trace("Total hours unchanged, no update needed");
                }
            }
            catch (Exception ex)
            {
                tracingService.Trace($"Error in CalculateTotalHours plugin: {ex.Message}");
                throw new InvalidPluginExecutionException($"An error occurred in the CalculateTotalHours plugin: {ex.Message}");
            }
        }

        private decimal ComputeTotalHours(Entity timesheetRecord, ITracingService tracingService)
        {
            // Handle time fields as text strings (e.g., "07:30", "08:10")
            TimeSpan? travel = GetTimeFromString(timesheetRecord, "dogma_travel", tracingService);
            TimeSpan? timeOnSite = GetTimeFromString(timesheetRecord, "dogma_timeonsite", tracingService);
            TimeSpan? timeOffSite = GetTimeFromString(timesheetRecord, "dogma_timeoffsite", tracingService);

            tracingService.Trace($"Travel Start Time: {travel}");
            tracingService.Trace($"Time On Site: {timeOnSite}");
            tracingService.Trace($"Time Off Site: {timeOffSite}");

            // Validate that we have the required timestamps
            if (!travel.HasValue || !timeOnSite.HasValue || !timeOffSite.HasValue)
            {
                tracingService.Trace("Missing required timestamps for calculation (travel, timeonsite, timeoffsite)");
                return 0;
            }

            // Calculate each component with midnight crossing detection:

            // 1. Travel time to site = (dogma_timeonsite - dogma_travel)
            decimal travelToSiteHours = CalculateTimeDifference(travel.Value, timeOnSite.Value, tracingService, "Travel to Site");

            // 2. Work time on site = (dogma_timeoffsite - dogma_timeonsite)
            decimal workTimeHours = CalculateTimeDifference(timeOnSite.Value, timeOffSite.Value, tracingService, "Work Time");

            // Total = Travel to site + Work time (removed travel back)
            decimal totalHours = travelToSiteHours + workTimeHours;

            tracingService.Trace($"Raw calculated hours: Travel({travelToSiteHours}) + Work({workTimeHours}) = {totalHours}");

            // Round to 2 decimal places, but avoid 0.00 result
            decimal roundedHours = Math.Round(totalHours, 2);
            if (roundedHours == 0.00m && totalHours > 0)
            {
                // If rounding would result in 0.00 but there was actual time, set minimum to 0.01
                totalHours = 0.01m;
            }
            else
            {
                totalHours = roundedHours;
            }

            tracingService.Trace($"Final calculated Total Hours: {totalHours}");

            return totalHours;
        }

        private decimal CalculateTimeDifference(TimeSpan startTime, TimeSpan endTime, ITracingService tracingService, string description)
        {
            TimeSpan timeDifference;

            // Check if end time is before start time (indicating next day)
            if (endTime < startTime)
            {
                // Add 24 hours to end time to account for crossing midnight
                timeDifference = (endTime + TimeSpan.FromDays(1)) - startTime;
                tracingService.Trace($"{description}: {endTime} (next day) - {startTime} = {timeDifference} = {(decimal)timeDifference.TotalHours} hours");
            }
            else
            {
                // Normal calculation - same day
                timeDifference = endTime - startTime;
                tracingService.Trace($"{description}: {endTime} - {startTime} = {timeDifference} = {(decimal)timeDifference.TotalHours} hours");
            }

            return (decimal)timeDifference.TotalHours;
        }

        private TimeSpan? GetTimeFromString(Entity entity, string fieldName, ITracingService tracingService)
        {
            try
            {
                if (!entity.Contains(fieldName) || entity[fieldName] == null)
                {
                    tracingService.Trace($"Field {fieldName} is null or missing");
                    return null;
                }

                // Get the string value
                string timeString = entity.GetAttributeValue<string>(fieldName);
                tracingService.Trace($"Field {fieldName} - String value: '{timeString}'");

                // Handle empty or whitespace strings
                if (string.IsNullOrWhiteSpace(timeString))
                {
                    tracingService.Trace($"Field {fieldName} is empty or whitespace");
                    return null;
                }

                // Try to parse the time string (e.g., "07:30", "08:10")
                if (TimeSpan.TryParse(timeString, out TimeSpan parsedTime))
                {
                    tracingService.Trace($"Successfully parsed {fieldName} from string '{timeString}' to TimeSpan: {parsedTime}");
                    return parsedTime;
                }
                else
                {
                    tracingService.Trace($"Failed to parse {fieldName} string value: '{timeString}'");
                    return null;
                }
            }
            catch (Exception ex)
            {
                tracingService.Trace($"Error getting time value for {fieldName}: {ex.Message}");
                tracingService.Trace($"Exception details: {ex.ToString()}");
                return null;
            }
        }
    }
}